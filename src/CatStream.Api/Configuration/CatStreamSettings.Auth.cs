namespace CatStream.Api;

public sealed partial class CatStreamSettings
{
    public static AuthSettings LoadAuth(IConfiguration configuration)
    {
        var tenant = Pick(configuration, "AZURE_TENANT_ID", "AzureAd:TenantId");
        var client = Pick(configuration, "AZURE_CLIENT_ID", "AzureAd:ClientId");
        var audience = Pick(configuration, "AZURE_AUDIENCE", "AzureAd:Audience");
        var entraFlag = Pick(configuration, "CATSTREAM_ENTRA_ENABLED", "CatStream:EntraEnabled");

        bool entra;
        if (entraFlag is null)
        {
            entra = tenant is not null && (client is not null || audience is not null);
        }
        else if (!bool.TryParse(entraFlag, out entra))
        {
            throw new InvalidOperationException("CATSTREAM_ENTRA_ENABLED must be true or false.");
        }

        if (entra && (tenant is null || (client is null && audience is null)))
        {
            throw new InvalidOperationException("Entra authentication requires a tenant id and a client id or audience.");
        }

        return new AuthSettings(
            entra,
            entra ? tenant : null,
            entra ? client : null,
            entra ? audience ?? client : null);
    }
}
