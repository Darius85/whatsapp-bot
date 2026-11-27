using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace WhatsAppBotApi.Controllers;

[ApiController]
[Route("api/whatsapp")]
public sealed class WhatsAppController(
    IConfiguration config, IHttpClientFactory clients, IMemoryCache cache, ILogger<WhatsAppController> log) : ControllerBase
{
    private static readonly SemaphoreSlim ConversationGate = new(1);
    private static readonly Option[] DemoOptions =
    [
        new("5", "😄 Excelente"), new("4", "🙂 Bueno"), new("3", "😐 Regular"),
        new("2", "🙁 Malo"), new("1", "😠 Muy malo")
    ];
    private static readonly Question[] DemoQuestions =
    [
        new("atencion", "¿Cómo calificarías la atención del personal?", DemoOptions),
        new("espera", "¿Qué te pareció el tiempo de espera de tu pedido?", DemoOptions),
        new("servicio", "¿Cómo calificarías el servicio en general?", DemoOptions)
    ];

    [HttpGet]
    public IActionResult Verify(
        [FromQuery(Name = "hub.mode")] string mode,
        [FromQuery(Name = "hub.verify_token")] string token,
        [FromQuery(Name = "hub.challenge")] string challenge)
    {
        var expected = config["WHATSAPP_VERIFY_TOKEN"];
        return mode == "subscribe" && !string.IsNullOrWhiteSpace(expected) && token == expected
            ? Content(challenge, "text/plain")
            : Unauthorized();
    }

    [HttpPost]
    public async Task<IActionResult> ReceiveMessage(CancellationToken cancellationToken)
    {
        log.LogInformation("WhatsApp webhook received");
        using var body = new MemoryStream();
        await Request.Body.CopyToAsync(body, cancellationToken);
        var payload = body.ToArray();
        if (!ValidSignature(payload))
        {
            log.LogWarning("WhatsApp webhook rejected: signature missing or invalid, or app secret not configured");
            return Unauthorized();
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            foreach (var entry in ArrayProperty(document.RootElement, "entry"))
            foreach (var change in ArrayProperty(entry, "changes"))
            {
                if (!change.TryGetProperty("value", out var value))
                    continue;

                foreach (var message in ArrayProperty(value, "messages"))
                    await ProcessMessage(message, cancellationToken);
            }
        }
        catch (JsonException)
        {
            return BadRequest();
        }
        catch (HttpRequestException error)
        {
            log.LogWarning("Countrybreak request failed. HTTP status: {Status}", error.StatusCode);
            return StatusCode(503);
        }

        return Ok();
    }

    private async Task ProcessMessage(JsonElement message, CancellationToken cancellationToken)
    {
        if (!message.TryGetProperty("from", out var sender) ||
            sender.GetString() is not { Length: > 0 } from ||
            !message.TryGetProperty("id", out var identifier) ||
            identifier.GetString() is not { Length: > 0 } messageId)
            return;

        if (from != config["COUNTRYBREAK_TEST_NUMBER"])
        {
            log.LogInformation("WhatsApp message ignored: sender does not match configured test number");
            return;
        }

        var text = message.TryGetProperty("text", out var body) && body.TryGetProperty("body", out var content)
            ? content.GetString()?.Trim() : null;
        var selectedRow = message.TryGetProperty("interactive", out var interactive) &&
            interactive.TryGetProperty("list_reply", out var reply) && reply.TryGetProperty("id", out var row)
            ? row.GetString() : null;
        if (string.IsNullOrWhiteSpace(text) && selectedRow is null)
            return;

        await ConversationGate.WaitAsync(cancellationToken);
        try
        {
            var processedKey = "countrybreak:message:" + messageId;
            if (cache.TryGetValue(processedKey, out _))
                return;

            // Mexican webhooks can include the legacy mobile prefix, while the test
            // recipient is registered in E.164 without that digit.
            var recipient = from.Length == 13 && from.StartsWith("521", StringComparison.Ordinal)
                ? "52" + from[3..]
                : from;
            await Reply(recipient, text ?? "", selectedRow, cancellationToken);
            cache.Set(processedKey, true, TimeSpan.FromHours(24));
        }
        finally
        {
            ConversationGate.Release();
        }
    }

    private async Task Reply(string from, string text, string? selectedRow, CancellationToken cancellationToken)
    {
        var sessionKey = "countrybreak:survey:" + from;
        var start = text.Equals("hola", StringComparison.OrdinalIgnoreCase) ||
                    text.Equals("countrybreak", StringComparison.OrdinalIgnoreCase);
        if (text.Equals("cancelar", StringComparison.OrdinalIgnoreCase))
        {
            await SendText(from, "Encuesta cancelada. Escribe hola para empezar de nuevo.", cancellationToken);
            cache.Remove(sessionKey);
            return;
        }

        if (start || !cache.TryGetValue<Conversation>(sessionKey, out var session) || session is null)
        {
            if (!TryGetSurveyUrl(out var surveyUrl))
            {
                session = new Conversation(null, DemoQuestions, false, false, []);
                await SendDemoQuestion(from, session, cancellationToken);
                cache.Set(sessionKey, session, TimeSpan.FromMinutes(30));
                return;
            }

            using var client = clients.CreateClient();
            var survey = await client.GetFromJsonAsync<Survey>(surveyUrl, cancellationToken);
            if (survey?.Preguntas is not { Length: > 0 } questions ||
                questions.Any(q => q.Opciones is not { Length: > 0 }) ||
                survey.Campos?.Any(f => f.Obligatorio && f.Nombre != "comentarios") == true)
            {
                await SendText(from, "Esta encuesta no se puede contestar por el chat de prueba.", cancellationToken);
                return;
            }

            session = new Conversation(surveyUrl, questions,
                survey.Campos?.Any(f => f.Nombre == "comentarios") == true,
                survey.Campos?.Any(f => f.Nombre == "comentarios" && f.Obligatorio) == true, []);
            await SendText(from, "Demo de opiniones de GreenBird para Countrybreak.\n\n" + Prompt(session), cancellationToken);
            cache.Set(sessionKey, session, TimeSpan.FromMinutes(30));
            return;
        }

        if (session.Url is null)
        {
            var question = session.Questions[session.Answers.Length];
            var selected = question.Opciones.FirstOrDefault(option => selectedRow == $"{question.Id}:{option.Id}");
            if (selected is null)
            {
                await SendDemoQuestion(from, session, cancellationToken);
                return;
            }

            session = session with { Answers = [..session.Answers, selected.Id] };
            if (session.Answers.Length == session.Questions.Length)
            {
                await SendText(from, "¡Gracias por contestar la demo de Countrybreak! Escribe hola para volver a empezar.", cancellationToken);
                cache.Remove(sessionKey);
                return;
            }

            await SendDemoQuestion(from, session, cancellationToken);
            cache.Set(sessionKey, session, TimeSpan.FromMinutes(30));
            return;
        }

        if (session.Answers.Length < session.Questions.Length)
        {
            var question = session.Questions[session.Answers.Length];
            if (!int.TryParse(text, out var choice) || choice < 1 || choice > question.Opciones.Length)
            {
                await SendText(from, "Responde con uno de los números de la lista.\n\n" + Prompt(session), cancellationToken);
                return;
            }

            session = session with { Answers = [..session.Answers, question.Opciones[choice - 1].Id] };
            if (session.Answers.Length < session.Questions.Length || session.HasComments)
            {
                await SendText(from, Prompt(session), cancellationToken);
                cache.Set(sessionKey, session, TimeSpan.FromMinutes(30));
                return;
            }
        }

        var comment = session.HasComments && !text.Equals("omitir", StringComparison.OrdinalIgnoreCase) ? text : null;
        if ((session.RequiresComments && comment is null) || comment?.Length > 500)
        {
            await SendText(from, "Escribe un comentario de hasta 500 caracteres.", cancellationToken);
            return;
        }

        var selections = session.Questions.Select((question, index) => (question.Id, Option: session.Answers[index]))
            .ToDictionary(answer => answer.Id, answer => answer.Option);
        using var submissionClient = clients.CreateClient();
        using var response = await submissionClient.PostAsJsonAsync(session.Url,
            new { selecciones = selections, comentarios = comment }, cancellationToken);
        response.EnsureSuccessStatusCode();
        cache.Remove(sessionKey);
        try
        {
            await SendText(from, "Gracias. Tu opinión de prueba quedó registrada en GreenBird.", cancellationToken);
        }
        catch (HttpRequestException error)
        {
            log.LogWarning("Opinion saved; confirmation failed. HTTP status: {Status}", error.StatusCode);
        }
    }

    private bool TryGetSurveyUrl(out Uri url)
    {
        if (Uri.TryCreate(config["GREENBIRD_BASE_URL"], UriKind.Absolute, out var root) &&
            root.Scheme == Uri.UriSchemeHttps &&
            Guid.TryParse(config["GREENBIRD_COUNTRYBREAK_SURVEY_ID"], out var surveyId))
        {
            url = new Uri(root, $"/api/encuestas/{surveyId}");
            return true;
        }

        url = null!;
        return false;
    }

    private static string Prompt(Conversation session)
    {
        var index = session.Answers.Length;
        if (index == session.Questions.Length)
            return session.RequiresComments ? "Cuéntanos qué podemos mejorar." :
                "Cuéntanos qué podemos mejorar o escribe omitir.";

        var question = session.Questions[index];
        var options = question.Opciones.Select((option, i) => $"{i + 1}. {option.Texto}");
        return question.Texto + "\n" + string.Join("\n", options);
    }

    private Task SendDemoQuestion(string recipient, Conversation session, CancellationToken cancellationToken)
    {
        var index = session.Answers.Length;
        var question = session.Questions[index];
        var rows = question.Opciones.Select(option => new
        {
            id = $"{question.Id}:{option.Id}",
            title = option.Texto
        }).ToArray();

        return Send(new
        {
            messaging_product = "whatsapp", to = recipient, type = "interactive",
            interactive = new
            {
                type = "list",
                header = new { type = "text", text = "Countrybreak · Demo" },
                body = new { text = $"Pregunta {index + 1} de {session.Questions.Length}\n{question.Texto}" },
                action = new
                {
                    button = "Elegir respuesta",
                    sections = new[] { new { title = "Califica el servicio", rows } }
                }
            }
        }, cancellationToken);
    }

    private Task SendText(string recipient, string text, CancellationToken cancellationToken) =>
        Send(new { messaging_product = "whatsapp", to = recipient, type = "text", text = new { body = text } },
            cancellationToken);

    private async Task Send(object payload, CancellationToken cancellationToken)
    {
        var accessToken = config["WHATSAPP_TOKEN"];
        var phoneId = config["WHATSAPP_PHONE_NUMBER_ID"];
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(phoneId))
            throw new HttpRequestException("WhatsApp credentials are missing.");

        using var client = clients.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var result = await client.PostAsJsonAsync($"https://graph.facebook.com/v25.0/{phoneId}/messages",
            payload, cancellationToken);
        if (!result.IsSuccessStatusCode)
        {
            try
            {
                var response = await result.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
                if (response.TryGetProperty("error", out var error))
                {
                    int? code = error.TryGetProperty("code", out var codeValue) &&
                        codeValue.ValueKind == JsonValueKind.Number && codeValue.TryGetInt32(out var parsedCode)
                        ? parsedCode : null;
                    int? subcode = error.TryGetProperty("error_subcode", out var subcodeValue) &&
                        subcodeValue.ValueKind == JsonValueKind.Number && subcodeValue.TryGetInt32(out var parsedSubcode)
                        ? parsedSubcode : null;
                    log.LogWarning("WhatsApp rejected the request. HTTP {Status}, Meta code {Code}, subcode {Subcode}",
                        (int)result.StatusCode, code, subcode);
                }
            }
            catch (JsonException)
            {
                log.LogWarning("WhatsApp returned a non-JSON error. HTTP {Status}", (int)result.StatusCode);
            }
        }
        result.EnsureSuccessStatusCode();
    }

    private bool ValidSignature(byte[] payload)
    {
        var secret = config["WHATSAPP_APP_SECRET"];
        var signature = Request.Headers["X-Hub-Signature-256"].ToString();
        if (string.IsNullOrWhiteSpace(secret) || !signature.StartsWith("sha256=", StringComparison.Ordinal))
            return false;

        try
        {
            var provided = Convert.FromHexString(signature["sha256=".Length..]);
            var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
            return CryptographicOperations.FixedTimeEquals(provided, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static IEnumerable<JsonElement> ArrayProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var array) &&
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : [];

    private sealed record Survey(Question[] Preguntas, Field[]? Campos);
    private sealed record Question(string Id, string Texto, Option[] Opciones);
    private sealed record Option(string Id, string Texto);
    private sealed record Field(string Nombre, bool Obligatorio);
    private sealed record Conversation(Uri? Url, Question[] Questions, bool HasComments, bool RequiresComments, string[] Answers);
}
