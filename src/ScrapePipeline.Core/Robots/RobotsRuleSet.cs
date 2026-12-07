using System.Text.RegularExpressions;

namespace ScrapePipeline.Core.Robots;

/// <summary>
/// The rules that apply to *this crawler* for one origin, already resolved.
/// <see cref="CanFetch"/> is the only thing the crawl loop is allowed to ask.
/// </summary>
public sealed class RobotsRuleSet
{
    /// <summary>Used when robots.txt could not be read at all (see RFC 9309 §3.3).</summary>
    public static readonly RobotsRuleSet AllowAll = new([], false, "no-restrictions");

    /// <summary>Used for a 401/403 on robots.txt: the site told us no.</summary>
    public static readonly RobotsRuleSet DisallowAll = new([], true, "forbidden");

    private readonly Rule[] _rules;

    internal RobotsRuleSet(Rule[] rules, bool denyEverything, string origin)
    {
        // RFC 9309 §2.2.2: the rule with the longest path pattern wins, and a tie
        // between an Allow and a Disallow of equal length goes to Allow.
        _rules = [.. rules
            .OrderByDescending(r => r.Path.Length)
            .ThenByDescending(r => r.Allow)];

        DenyEverything = denyEverything;
        Origin = origin;
    }

    public bool DenyEverything { get; }

    public string Origin { get; }

    public int RuleCount => _rules.Length;

    public IReadOnlyList<Uri> Sitemaps { get; internal set; } = [];

    public bool CanFetch(Uri url)
    {
        if (DenyEverything)
            return false;

        var path = url.PathAndQuery;

        foreach (var rule in _rules)
        {
            if (rule.Matches(path))
                return rule.Allow;
        }

        return true;
    }

    internal readonly record struct Rule(bool Allow, string Path)
    {
        /// <summary>
        /// Glob-ish per RFC 9309 §2.2.1: '*' is any run of characters, and a
        /// trailing '$' anchors the end. Everything else is a literal prefix match.
        /// </summary>
        public bool Matches(string path)
        {
            var pattern = Path;
            var anchored = false;

            if (pattern.EndsWith("$", StringComparison.Ordinal))
            {
                anchored = true;
                pattern = pattern[..^1];
            }

            if (!pattern.Contains('*'))
            {
                return anchored
                    ? path.Equals(pattern, StringComparison.Ordinal)
                    : path.StartsWith(pattern, StringComparison.Ordinal);
            }

            var regex = Regex.Escape(pattern).Replace("\\*", ".*");
            var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

            return anchored
                ? Regex.IsMatch(path, "^" + regex + "$", options)
                : Regex.IsMatch(path, "^" + regex, options);
        }
    }
}
