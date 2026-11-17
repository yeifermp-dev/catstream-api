namespace CatStream.Api;

public sealed class CorrectionInput
{
    public string? Label { get; set; }
    public string? Status { get; set; }

    public static bool TryNormalize(CorrectionInput input, out string? label, out string status, out string error)
    {
        label = null;
        status = "";
        var hasLabel = input.Label is not null;
        var hasStatus = input.Status is not null;
        if (hasLabel == hasStatus)
        {
            error = "correction requires a label or a status of skip or unclear";
            return false;
        }

        if (hasLabel)
        {
            if (string.IsNullOrWhiteSpace(input.Label))
            {
                error = "unknown label";
                return false;
            }

            label = input.Label;
            status = "labeled";
            error = "";
            return true;
        }

        if (input.Status is not ("skip" or "unclear"))
        {
            error = "status must be skip or unclear";
            return false;
        }

        status = input.Status;
        error = "";
        return true;
    }
}
