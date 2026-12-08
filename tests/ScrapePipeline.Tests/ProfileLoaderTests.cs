using ScrapePipeline.Core;
using ScrapePipeline.Web;
using Xunit;

namespace ScrapePipeline.Tests;

/// <summary>
/// Recipe loading: the promise is that a broken site recipe fails on the operator's
/// machine in half a second, not on a client's server nine minutes into a crawl.
/// </summary>
public class ProfileLoaderTests
{
    private const string Minimal = """
        {
          "name": "shop",
          "seedUrls": ["https://shop.example/"],
          "extract": { "fields": [{ "name": "title", "selector": "h1" }] }
        }
        """;

    private static string Recipe(string body) => $$"""{ "name": "shop", {{body}} }""";

    [Theory]
    [InlineData(""" "seedUrls": [], "extract": { "fields": [{ "name": "a" }] } """, "at least one seedUrl")]
    [InlineData(""" "seedUrls": ["mailto:ops@example.com"], "extract": { "fields": [{ "name": "a" }] } """, "not an absolute http(s) URL")]
    [InlineData(""" "seedUrls": ["https://shop.example/"], "extract": { "fields": [] } """, "extract.fields is empty")]
    [InlineData(""" "seedUrls": ["https://shop.example/"], "extract": { "fields": [{ "name": "a" }, { "name": "a" }] } """, "duplicate field name")]
    [InlineData(""" "seedUrls": ["https://shop.example/"], "extract": { "fields": [{ "name": "link", "kind": "Url" }] } """, "kind=url but names no attribute")]
    [InlineData(""" "seedUrls": ["https://shop.example/"], "extract": { "keyField": "sku", "fields": [{ "name": "a" }] } """, "is not one of the declared fields")]
    [InlineData(""" "seedUrls": ["https://shop.example/"], "follow": { "maxDepth": 13 }, "extract": { "fields": [{ "name": "a" }] } """, "maxDepth must be 0..12")]
    [InlineData(""" "seedUrls": ["https://shop.example/"], "follow": { "maxLinksPerPage": 0 }, "extract": { "fields": [{ "name": "a" }] } """, "maxLinksPerPage must be at least 1")]
    [InlineData(""" "seedUrls": ["https://shop.example/"], "follow": { "denyPathPatterns": [""] }, "extract": { "fields": [{ "name": "a" }] } """, "empty entry, which matches every URL")]
    [InlineData(""" "seedUrls": ["https://shop.example/"], "extractPathPrefixes": ["catalogue"], "extract": { "fields": [{ "name": "a" }] } """, "must start with /")]
    [InlineData(""" "seedUrls": ["https://shop.example/"], "extract": { "itemSelector": "article[", "fields": [{ "name": "a" }] } """, "article[")]
    [InlineData(""" "seedUrls": ["https://shop.example/"], "extract": { "fields": [{ "name": "a", "regex": "(" }] } """, "invalid regex")]
    public void A_recipe_that_would_fail_is_refused_with_the_reason(string body, string expected)
    {
        var error = Assert.Throws<ProfileValidationException>(() => ProfileLoader.LoadJson(Recipe(body)));

        Assert.Contains(expected, string.Join(" | ", error.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public void A_recipe_with_no_name_at_all_is_refused()
    {
        var error = Assert.Throws<ProfileValidationException>(() => ProfileLoader.LoadJson(
            """{ "name": "", "seedUrls": ["https://shop.example/"], "extract": { "fields": [{ "name": "a" }] } }"""));

        Assert.Contains("name is required", string.Join(" | ", error.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_defect_arrives_at_once_rather_than_one_per_run()
    {
        var error = Assert.Throws<ProfileValidationException>(() => ProfileLoader.LoadJson(
            """{ "name": "", "seedUrls": [], "extract": { "keyField": "sku", "fields": [{ "name": "link", "kind": "Url" }] } }"""));

        // no name, no seeds, kind=url with no attribute, key not declared.
        Assert.Equal(4, error.Errors.Count);
        Assert.Contains("problem(s)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_recipe_that_is_just_right_loads()
    {
        var profile = ProfileLoader.LoadJson(Minimal);

        Assert.Equal("shop", profile.Name);
        Assert.Equal("title", Assert.Single(profile.Extract.Fields).Name);
        Assert.Empty(ProfileLoader.Validate(profile));
    }

    [Fact]
    public void A_recipe_may_be_commented_and_have_a_trailing_comma()
    {
        var profile = ProfileLoader.LoadJson("""
            {
              // operators annotate the recipe they ship to a client
              "name": "shop",
              "seedUrls": ["https://shop.example/"],
              "extract": { "fields": [{ "name": "title", "selector": "h1" },] },
            }
            """);

        Assert.Equal("shop", profile.Name);
    }

    [Fact]
    public void Not_json_at_all_is_a_recipe_problem_not_a_crash() =>
        Assert.Throws<ProfileValidationException>(() => ProfileLoader.LoadJson("{ name: shop", "shop.json"));

    [Fact]
    public void The_error_names_the_file_the_operator_has_to_edit()
    {
        var error = Assert.Throws<ProfileValidationException>(() => ProfileLoader.LoadJson("{}", "shop.json"));

        Assert.Equal("shop.json", error.SourceName);
        Assert.StartsWith("shop.json:", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("books.toscrape.com.json")]
    [InlineData("quotes.toscrape.com.json")]
    [InlineData("books-detail.json")]
    public void The_recipes_shipped_in_samples_load(string file)
    {
        // A recipe that rots silently is worse than no recipe: it is the one a client
        // runs at 2am and blames the crawler for.
        var path = Path.Combine(SamplesDirectory(), file);
        Assert.True(File.Exists(path), $"missing sample {path}");

        var profile = ProfileLoader.LoadFile(path);

        Assert.NotEmpty(profile.SeedUrls);
        Assert.NotEmpty(profile.Extract.Fields);
        Assert.Empty(ProfileLoader.Validate(profile));
    }

    private static string SamplesDirectory()
    {
        // Tests run from bin/Debug/net8.0; the samples live at the repo root four up.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "samples")))
            dir = dir.Parent;

        return dir is null
            ? throw new InvalidOperationException("could not locate the samples directory")
            : Path.Combine(dir.FullName, "samples");
    }
}
