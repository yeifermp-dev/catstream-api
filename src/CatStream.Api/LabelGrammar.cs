namespace CatStream.Api;

/// <summary>
/// Worker label scheme. Cat names are the prefix of <c>&lt;cat&gt;_eating</c> and
/// <c>&lt;cat&gt;_drinking</c>. Scene labels are whole tokens, not cat names.
/// </summary>
public static class LabelGrammar
{
    private static readonly (string Label, string Activity)[] SceneLabels =
    [
        ("cat_present", "present"),
        ("human", "human"),
        ("empty", "empty"),
    ];

    private static readonly (string Suffix, string Activity)[] ActivitySuffixes =
    [
        ("_eating", "eating"),
        ("_drinking", "drinking"),
    ];

    public static bool TryParse(string? label, out LabelMeaning meaning)
    {
        meaning = default;
        if (string.IsNullOrWhiteSpace(label))
        {
            return false;
        }

        var value = label.Trim();
        foreach (var (scene, activity) in SceneLabels)
        {
            if (!string.Equals(value, scene, StringComparison.Ordinal))
            {
                continue;
            }

            meaning = new LabelMeaning(null, activity);
            return true;
        }

        foreach (var (suffix, activity) in ActivitySuffixes)
        {
            if (!value.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            var cat = value[..^suffix.Length];
            if (cat.Length == 0 || cat.Contains(' ') || cat.Contains('/') || cat.Contains('\\'))
            {
                return false;
            }

            meaning = new LabelMeaning(cat, activity);
            return true;
        }

        return false;
    }
}

public readonly record struct LabelMeaning(string? Cat, string Activity);
