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
    private const string MenuImage = "https://whatsapp-bot-4wyj.onrender.com/assets/countrybreak-menu.png";
    private static readonly Package[] Packages =
    [
        new("clasico", "Combo Cl\u00E1sico", "1 hamburguesa cl\u00E1sica, papas y refresco"),
        new("doble", "Combo Doble", "1 hamburguesa doble, papas y refresco"),
        new("duo", "Paquete D\u00FAo", "2 hamburguesas cl\u00E1sicas, 2 papas y 2 refrescos")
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
            (interactive.TryGetProperty("button_reply", out var reply) ||
             interactive.TryGetProperty("list_reply", out reply)) && reply.TryGetProperty("id", out var row)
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

    private async Task Reply(string from, string text, string? selectedButton, CancellationToken cancellationToken)
    {
        var sessionKey = "countrybreak:order:" + from;
        if (text.Equals("cancelar", StringComparison.OrdinalIgnoreCase) || selectedButton == "pedido:cancelar")
        {
            await SendText(from, "Pedido de prueba cancelado. Escribe hola para comenzar otro.", cancellationToken);
            cache.Remove(sessionKey);
            return;
        }

        if (text.Equals("hola", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("menu", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("men\u00FA", StringComparison.OrdinalIgnoreCase) ||
            !cache.TryGetValue<Order>(sessionKey, out var order) || order is null)
        {
            await SendMenu(from, cancellationToken);
            cache.Set(sessionKey, new Order(), TimeSpan.FromMinutes(30));
            return;
        }

        if (order.Package is null)
        {
            var package = Packages.FirstOrDefault(item => selectedButton == "paquete:" + item.Id);
            if (package is null)
            {
                await SendMenu(from, cancellationToken);
                return;
            }

            await SendText(from, $"Elegiste {package.Name}. \u00BFCu\u00E1ntos paquetes quieres? Escribe un n\u00FAmero del 1 al 10.", cancellationToken);
            cache.Set(sessionKey, new Order(package), TimeSpan.FromMinutes(30));
            return;
        }

        if (order.Quantity == 0)
        {
            if (!int.TryParse(text, out var quantity) || quantity is < 1 or > 10)
            {
                await SendText(from, "Escribe una cantidad del 1 al 10.", cancellationToken);
                return;
            }

            order = order with { Quantity = quantity };
            await SendSummary(from, order, cancellationToken);
            cache.Set(sessionKey, order, TimeSpan.FromMinutes(30));
            return;
        }

        if (selectedButton != "pedido:confirmar")
        {
            await SendSummary(from, order, cancellationToken);
            return;
        }

        await SendText(from, $"\u00A1Listo! Simulaste un pedido de {order.Quantity} \u00D7 {order.Package.Name}. " +
            "Esta demo no env\u00EDa pedidos al restaurante ni realiza cobros. Escribe hola para probar de nuevo.", cancellationToken);
        cache.Remove(sessionKey);
    }

    private Task SendMenu(string recipient, CancellationToken cancellationToken) => SendButtons(recipient,
        "Countrybreak \u00B7 Men\u00FA de demostraci\u00F3n\n\n" +
        string.Join("\n", Packages.Select(package => $"{package.Name}: {package.Description}")) +
        "\n\n\u00BFQu\u00E9 paquete quieres ordenar?",
        Packages.Select(package => ("paquete:" + package.Id, package.Name)), MenuImage, cancellationToken);

    private Task SendSummary(string recipient, Order order, CancellationToken cancellationToken) =>
        SendButtons(recipient, $"Tu pedido de prueba: {order.Quantity} \u00D7 {order.Package!.Name}. \u00BFQuieres confirmarlo?",
            [("pedido:confirmar", "Confirmar"), ("pedido:cancelar", "Cancelar")], null, cancellationToken);

    private Task SendButtons(string recipient, string text, IEnumerable<(string Id, string Title)> choices,
        string? imageUrl, CancellationToken cancellationToken)
    {
        var buttons = choices.Select(choice => new
        {
            type = "reply",
            reply = new { id = choice.Id, title = choice.Title }
        }).ToArray();
        var interactive = new Dictionary<string, object>
        {
            ["type"] = "button",
            ["body"] = new { text },
            ["action"] = new { buttons }
        };
        if (imageUrl is not null)
            interactive["header"] = new { type = "image", image = new { link = imageUrl } };

        return Send(new { messaging_product = "whatsapp", to = recipient, type = "interactive", interactive },
            cancellationToken);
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

    private sealed record Package(string Id, string Name, string Description);
    private sealed record Order(Package? Package = null, int Quantity = 0);
}
