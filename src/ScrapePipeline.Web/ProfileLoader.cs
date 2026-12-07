using System.Text.Json;
using System.Text.Json.Serialization;
using AngleSharp.Css.Parser;
using ScrapePipeline.Core.Urls;

namespace ScrapePipeline.Web;

/// <summary>
/// Reads a recipe and refuses to load a broken one. The alternative — a crawl that
/// starts, runs for nine minutes against a live site, and then produces an empty
/// table because a selector had one unmatched bracket — is the single most common
/// way a scraper "works on my machine".
/// </summary>
public static class ProfileLoader
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = [new JsonStringEnumConverter()],
    };

    public static ScrapeProfile LoadFile(string path) => LoadJson(File.ReadAllText(path), Path.GetFileName(path));

    public static ScrapeProfile LoadJson(string json, string sourceName = "<json>")
    {
        ScrapeProfile profile;
        try
        {
            profile = JsonSerializer.Deserialize<ScrapeProfile>(json, Json)
                ?? throw new ProfileValidationException(sourceName, ["file is empty"]);
        }
        catch (JsonException ex)
        {
            throw new ProfileValidationException(sourceName, [$"not valid JSON: {ex.Message}"]);
        }

        var errors = Validate(profile);
        if (errors.Count > 0)
            throw new ProfileValidationException(sourceName, errors);

        return profile;
    }

    /// <summary>Every problem at once, because fixing them one rebuild at a time is punishment.</summary>
    public static IReadOnlyList<string> Validate(ScrapeProfile profile)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(profile.Name))
            errors.Add("name is required");

        if (profile.SeedUrls.Count == 0)
            errors.Add("at least one seedUrl is required");

        foreach (var seed in profile.SeedUrls)
        {
            if (!UrlNormalizer.TryNormalize(seed, null, out _) || string.IsNullOrWhiteSpace(seed))
                errors.Add($"seedUrl is not an absolute http(s) URL: \"{seed}\"");
        }

        if (profile.Extract.Fields.Count == 0)
            errors.Add("extract.fields is empty: the crawl would store nothing");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in profile.Extract.Fields)
        {
            if (string.IsNullOrWhiteSpace(field.Name))
            {
                errors.Add("a field has no name");
                continue;
            }

            if (!names.Add(field.Name))
                errors.Add($"duplicate field name \"{field.Name}\": the second one would overwrite the first");

            if (field.Kind == FieldKind.Url && field.Attribute is null)
                errors.Add($"field \"{field.Name}\" is kind=url but names no attribute (use href or src)");

            if (field.Regex is not null)
            {
                try
                {
                    _ = new System.Text.RegularExpressions.Regex(field.Regex);
                }
                catch (ArgumentException ex)
                {
                    errors.Add($"field \"{field.Name}\" has an invalid regex: {ex.Message}");
                }
            }

            // Compiling the selector proves it parses, which is the last point where
            // a typo is cheap: at query time an unparseable selector is a silent
            // empty result set, and an empty table looks like an empty site.
            var selector = string.IsNullOrEmpty(field.Selector) ? profile.Extract.ItemSelector : field.Selector;
            var error = CompileSelector(selector, $"field \"{field.Name}\"");
            if (error is not null)
                errors.Add(error);
        }

        var itemError = CompileSelector(profile.Extract.ItemSelector, "extract.itemSelector");
        if (itemError is not null)
            errors.Add(itemError);

        if (profile.Extract.KeyField is { Length: > 0 } key && !names.Contains(key))
            errors.Add($"extract.key \"{key}\" is not one of the declared fields");

        if (profile.Follow.MaxDepth is < 0 or > 12)
            errors.Add($"follow.maxDepth must be 0..12, got {profile.Follow.MaxDepth}");

        if (profile.Follow.MaxLinksPerPage < 1)
            errors.Add("follow.maxLinksPerPage must be at least 1");

        foreach (var pattern in profile.Follow.DenyPathPatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                errors.Add("follow.denyPathPatterns has an empty entry, which matches every URL");
        }

        foreach (var prefix in profile.ExtractPathPrefixes)
        {
            if (!prefix.StartsWith('/', StringComparison.Ordinal))
                errors.Add($"extractPathPrefixes entry \"{prefix}\" must start with / (it is matched against the path)");
        }

        return errors;
    }

    private static string? CompileSelector(string selector, string what)
    {
        if (string.IsNullOrEmpty(selector))
            return null;

        try
        {
            // AngleSharp's selector constructor reports an unparseable list by
            // returning null, and throws from the tokenizer for some inputs. Both
            // mean the same thing here, and the input is somebody's config file, so
            // the answer is "this selector is not usable" rather than a typed
            // exception the caller would have to know a library's taxonomy for.
            return new CssSelectorParser().ParseSelector(selector) is null
                ? $"{what}: \"{selector}\" parsed to nothing"
                : null;
        }
        catch (Exception ex)
        {
            return $"{what}: \"{selector}\" — {ex.Message}";
        }
    }
}

/// <summary>
/// Raised for a recipe that will not run. Carries every defect so the fix is one
/// edit rather than a loop of rebuild-and-hope.
/// </summary>
public sealed class ProfileValidationException : Exception
{
    public ProfileValidationException(string sourceName, IReadOnlyList<string> errors)
        : base($"{sourceName}: {errors.Count} problem(s)\n  - " + string.Join("\n  - ", errors))
    {
        SourceName = sourceName;
        Errors = errors;
    }

    public string SourceName { get; }

    public IReadOnlyList<string> Errors { get; }
}
