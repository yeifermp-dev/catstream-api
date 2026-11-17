using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CatStream.Api;

public sealed class ExpoPushClient
{
    public const string BaseUrl = "https://exp.host/--/api/v2/";
    public const string DeviceNotRegistered = "DeviceNotRegistered";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly HttpClient _http;
    private readonly string? _accessToken;

    public ExpoPushClient(HttpClient http, CatStreamSettings settings)
    {
        _http = http;
        _http.BaseAddress ??= new Uri(BaseUrl);
        _accessToken = settings.Push.ExpoAccessToken;
    }

    public async Task<IReadOnlyList<ExpoTicket>> SendAsync(IReadOnlyList<ExpoMessage> messages, CancellationToken cancellationToken)
    {
        var payload = messages.Select(message => new
        {
            to = message.To,
            title = "CatStream",
            body = message.Body,
            sound = "default",
            data = message.Data,
        }).ToArray();
        var json = await PostAsync("push/send", payload, cancellationToken);
        return ParseTickets(json, messages.Select(message => message.To).ToArray());
    }

    public async Task<IReadOnlyDictionary<string, string?>> GetReceiptsAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<string, string?>(StringComparer.Ordinal);
        }

        var json = await PostAsync("push/getReceipts", new { ids }, cancellationToken);
        return ParseReceipts(json);
    }

    private async Task<string> PostAsync(string path, object payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, Json), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(_accessToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        }

        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException("Expo push request failed with status " + (int)response.StatusCode + ".");
        }

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    internal static IReadOnlyList<ExpoTicket> ParseTickets(string json, IReadOnlyList<string> tokensInOrder)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Expo push send response did not include tickets.");
        }

        var tickets = new List<ExpoTicket>();
        var index = 0;
        foreach (var item in data.EnumerateArray())
        {
            var token = index < tokensInOrder.Count ? tokensInOrder[index] : "";
            index++;
            var ok = item.TryGetProperty("status", out var status) && status.GetString() == "ok";
            var id = item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            tickets.Add(new ExpoTicket(token, id, ok, ReadError(item)));
        }

        if (tickets.Count != tokensInOrder.Count)
        {
            throw new InvalidOperationException("Expo push ticket count did not match the batch.");
        }

        return tickets;
    }

    internal static IReadOnlyDictionary<string, string?> ParseReceipts(string json)
    {
        using var document = JsonDocument.Parse(json);
        var receipts = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return receipts;
        }

        foreach (var property in data.EnumerateObject())
        {
            var ok = property.Value.TryGetProperty("status", out var status) && status.GetString() == "ok";
            receipts[property.Name] = ok ? null : ReadError(property.Value);
        }

        return receipts;
    }

    private static string? ReadError(JsonElement item)
    {
        if (item.TryGetProperty("details", out var details)
            && details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.String)
        {
            return error.GetString();
        }

        return null;
    }
}

public sealed record ExpoMessage(string To, string Body, IReadOnlyDictionary<string, string> Data);

public sealed record ExpoTicket(string Token, string? Id, bool Ok, string? Error);
