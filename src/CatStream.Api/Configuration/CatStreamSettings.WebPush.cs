namespace CatStream.Api;

public sealed partial class CatStreamSettings
{
    private static WebPushSettings LoadWebPush(IConfiguration configuration)
    {
        var enabled = ParseBool(Pick(configuration, "CATSTREAM_WEBPUSH_ENABLED", "CatStream:WebPushEnabled"), false, "CATSTREAM_WEBPUSH_ENABLED");
        if (!enabled)
        {
            return WebPushSettings.Disabled;
        }

        var publicKey = Pick(configuration, "CATSTREAM_VAPID_PUBLIC_KEY", "CatStream:VapidPublicKey");
        var privateKey = Pick(configuration, "CATSTREAM_VAPID_PRIVATE_KEY", "CatStream:VapidPrivateKey");
        var privateFile = Pick(configuration, "CATSTREAM_VAPID_PRIVATE_KEY_FILE", "CatStream:VapidPrivateKeyFile");
        var subject = Pick(configuration, "CATSTREAM_VAPID_SUBJECT", "CatStream:VapidSubject");
        var missing = new List<string>();
        if (publicKey is null)
        {
            missing.Add("CATSTREAM_VAPID_PUBLIC_KEY");
        }

        if (privateKey is null && privateFile is null)
        {
            missing.Add("CATSTREAM_VAPID_PRIVATE_KEY or CATSTREAM_VAPID_PRIVATE_KEY_FILE");
        }

        if (subject is null)
        {
            missing.Add("CATSTREAM_VAPID_SUBJECT");
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "CATSTREAM_WEBPUSH_ENABLED is true but required Web Push settings are missing: " + string.Join(", ", missing) + ".");
        }

        if (!VapidKeys.IsSubject(subject))
        {
            throw new InvalidOperationException("CATSTREAM_VAPID_SUBJECT must be a mailto: address or an absolute http(s) URL.");
        }

        string material;
        string sourceName;
        if (privateFile is not null)
        {
            if (!VapidKeys.TryReadPrivateFile(privateFile, out material, out var fileError))
            {
                throw new InvalidOperationException(fileError);
            }

            sourceName = "CATSTREAM_VAPID_PRIVATE_KEY_FILE";
        }
        else
        {
            material = privateKey!;
            sourceName = "CATSTREAM_VAPID_PRIVATE_KEY";
        }

        if (!VapidKeys.TryLoadPair(publicKey!, material, sourceName, out var normalizedPrivate, out var keyError))
        {
            throw new InvalidOperationException(keyError);
        }

        return new WebPushSettings(true, publicKey, normalizedPrivate, subject);
    }
}
