using WebPush;
using WebPush.Model;

namespace CatStream.Api;

public enum WebPushResult
{
    Sent,
    Gone,
    Failed,
}

public sealed class WebPushSendResult
{
    public WebPushSendResult(WebPushResult result, int? statusCode)
    {
        Result = result;
        StatusCode = statusCode;
    }

    public WebPushResult Result { get; }
    public int? StatusCode { get; }

    public override string ToString()
    {
        return Result + ":" + (StatusCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-");
    }
}

public sealed class WebPushSubscriptionTarget
{
    public WebPushSubscriptionTarget(long id, string endpoint, string p256dh, string auth)
    {
        Id = id;
        Endpoint = endpoint;
        P256dh = p256dh;
        Auth = auth;
    }

    public long Id { get; }
    public string Endpoint { get; }
    public string P256dh { get; }
    public string Auth { get; }

    public override string ToString()
    {
        return "web-push-subscription:" + Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}

public sealed class WebPushMessage
{
    public WebPushMessage(string payload, string topic)
    {
        Payload = payload;
        Topic = topic;
    }

    public string Payload { get; }
    public string Topic { get; }

    public override string ToString()
    {
        return "web-push-message";
    }
}

public interface IWebPushSender
{
    Task<WebPushSendResult> SendAsync(WebPushSubscriptionTarget target, WebPushMessage message, CancellationToken cancellationToken);
}

public sealed class WebPushClientSender : IWebPushSender
{
    public const int TtlSeconds = 3600;

    private readonly WebPushClient _client;
    private readonly VapidDetails _vapid;

    public WebPushClientSender(HttpClient http, WebPushSettings settings)
    {
        if (!settings.Enabled || settings.PublicKey is null || settings.PrivateKey is null || settings.Subject is null)
        {
            throw new InvalidOperationException("Web Push is not configured.");
        }

        _client = new WebPushClient(http);
        _vapid = new VapidDetails(settings.Subject, settings.PublicKey, settings.PrivateKey);
    }

    public async Task<WebPushSendResult> SendAsync(WebPushSubscriptionTarget target, WebPushMessage message, CancellationToken cancellationToken)
    {
        var subscription = new PushSubscription(target.Endpoint, target.P256dh, target.Auth);
        var options = new WebPushOptions
        {
            VapidDetails = _vapid,
            TTL = TtlSeconds,
            ContentEncoding = ContentEncoding.Aes128gcm,
            Urgency = Urgency.Normal,
            Topic = message.Topic,
        };

        try
        {
            await _client.SendNotificationAsync(subscription, message.Payload, options, cancellationToken);
            return new WebPushSendResult(WebPushResult.Sent, StatusCodes.Status201Created);
        }
        catch (WebPushException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
        {
            return new WebPushSendResult(WebPushResult.Gone, (int)ex.StatusCode);
        }
        catch (WebPushException ex)
        {
            return new WebPushSendResult(WebPushResult.Failed, (int)ex.StatusCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidEncryptionDetailsException or ArgumentException)
        {
            return new WebPushSendResult(WebPushResult.Failed, null);
        }
    }
}
