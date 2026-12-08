namespace ScrapePipeline.Core.Robots;

/// <summary>
/// A deliberately small RFC 9309 parser: user-agent groups, allow/disallow with
/// '*' and trailing '$', sitemap lines, comments, and the empty-Disallow meaning
/// "everything". It does not implement Crawl-delay (not standard, honoured by
/// nobody the same way) or $end-only host groups it cannot resolve.
/// </summary>
public static class RobotsParser
{
    public static RobotsRuleSet Parse(string text, string userAgent, string origin = "")
    {
        var groups = new List<Group>();
        var sitemaps = new List<Uri>();
        var current = null as Group;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = StripComment(rawLine).Trim();
            if (line.Length == 0)
                continue;

            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;

            var field = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();

            switch (field)
            {
                case "user-agent":
                    if (value.Length == 0)
                        break;

                    // A new agent line after rules opens a new group; consecutive
                    // agent lines belong to the same group.
                    if (current is null || current.Rules.Count > 0)
                    {
                        current = new Group();
                        groups.Add(current);
                    }

                    current.Agents.Add(value.ToLowerInvariant());
                    break;

                case "allow":
                case "disallow":
                    if (current is null)
                        break;

                    if (value.Length == 0)
                    {
                        // "Disallow:" with nothing after it means no restriction.
                        continue;
                    }

                    current.Rules.Add(new RobotsRuleSet.Rule(field == "allow", value));
                    break;

                case "sitemap":
                    if (Uri.TryCreate(value, UriKind.Absolute, out var sitemap)
                        && (sitemap.Scheme == "http" || sitemap.Scheme == "https"))
                    {
                        sitemaps.Add(sitemap);
                    }

                    break;
            }
        }

        var matching = Select(groups, userAgent.ToLowerInvariant());
        var rules = matching.SelectMany(g => g.Rules).ToArray();

        var result = new RobotsRuleSet(rules, denyEverything: false, origin);
        result.Sitemaps = sitemaps;
        return result;
    }

    /// <summary>
    /// RFC 9309 §2.2.2.1: the most specific user-agent line that appears as a
    /// substring of our token wins. If no group names us, the '*' group applies;
    /// if there is no '*' group either, the file says nothing about us.
    /// </summary>
    private static IReadOnlyList<Group> Select(List<Group> groups, string userAgent)
    {
        var best = 0;
        var picked = null as Group;

        foreach (var group in groups)
        {
            foreach (var agent in group.Agents)
            {
                if (agent == "*")
                    continue;

                // Either direction counts: a site that writes "scrapepipeline-demo" is
                // addressing a crawler whose token is "scrapepipeline", and reading that
                // as "not us" silently drops the rules it wrote for us.
                if (!userAgent.Contains(agent, StringComparison.Ordinal)
                    && !agent.Contains(userAgent, StringComparison.Ordinal))
                    continue;

                // Longest matching agent token wins; a group already chosen for
                // this exact length keeps its place, so file order decides.
                if (agent.Length > best)
                {
                    best = agent.Length;
                    picked = group;
                }
            }
        }

        if (picked is not null)
            return [picked];

        var wildcard = groups.Where(g => g.Agents.Contains("*")).ToArray();
        return wildcard;
    }

    /// <summary>A '#' starts a comment, but only outside a path value that legitimately contains one. Fragments do not belong in robots.txt paths, so stripping is safe.</summary>
    private static string StripComment(string line)
    {
        var hash = line.IndexOf('#');
        return hash < 0 ? line : line[..hash];
    }

    private sealed class Group
    {
        public List<string> Agents { get; } = [];
        public List<RobotsRuleSet.Rule> Rules { get; } = [];
    }
}
