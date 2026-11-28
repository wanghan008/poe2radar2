using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace POE2Radar.Overlay;

/// <summary>
/// Checks the upstream project and this fork independently. Repository names are loaded from
/// radar_settings.json so either source can be changed without recompiling.
/// </summary>
internal static class UpdateChecker
{
    private static readonly Regex RepositoryPattern = new(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.Compiled);
    private static readonly Regex VersionPattern = new(@"^[vV]?(\d+)\.(\d+)\.(\d+)(?:[-+].*)?$", RegexOptions.Compiled);

    public static string Current
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public sealed record SourceResult(
        string Repository,
        string? Latest,
        bool UpdateAvailable,
        string Url,
        bool Checked);

    public sealed record Result(
        string Current,
        SourceResult Upstream,
        SourceResult Fork);

    /// <summary>Check both sources independently; failure of one never hides the other.</summary>
    public static async Task<Result> CheckAsync(string upstreamRepository, string forkRepository)
    {
        var current = Current;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("POE2Radar-UpdateCheck");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        var upstreamTask = CheckRepositoryAsync(http, upstreamRepository, current);
        var forkTask = CheckRepositoryAsync(http, forkRepository, current);
        await Task.WhenAll(upstreamTask, forkTask);

        return new Result(current, await upstreamTask, await forkTask);
    }

    private static async Task<SourceResult> CheckRepositoryAsync(HttpClient http, string repository, string current)
    {
        repository = (repository ?? string.Empty).Trim().Trim('/');
        var page = RepositoryPattern.IsMatch(repository)
            ? $"https://github.com/{repository}/releases"
            : "https://github.com";

        if (!RepositoryPattern.IsMatch(repository))
            return new SourceResult(repository, null, false, page, false);

        try
        {
            string? latest = null;
            var url = page;

            using var release = await http.GetAsync($"https://api.github.com/repos/{repository}/releases/latest");
            if (release.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await release.Content.ReadAsStringAsync());
                latest = doc.RootElement.TryGetProperty("tag_name", out var tag) ? tag.GetString() : null;
                if (doc.RootElement.TryGetProperty("html_url", out var html) &&
                    html.GetString() is { Length: > 0 } releaseUrl)
                    url = releaseUrl;
            }
            else
            {
                // A repository may not have a formal Release yet. Fall back to its version tags.
                using var tagsResponse = await http.GetAsync($"https://api.github.com/repos/{repository}/tags");
                tagsResponse.EnsureSuccessStatusCode();
                using var tags = JsonDocument.Parse(await tagsResponse.Content.ReadAsStringAsync());
                int[]? best = null;

                foreach (var item in tags.RootElement.EnumerateArray())
                {
                    var name = item.TryGetProperty("name", out var tag) ? tag.GetString() : null;
                    var version = ParseVersion(name);
                    if (version != null && (best == null || Compare(version, best) > 0))
                    {
                        best = version;
                        latest = name;
                    }
                }
            }

            var latestVersion = ParseVersion(latest);
            var currentVersion = ParseVersion(current);
            var available = latestVersion != null && currentVersion != null &&
                            Compare(latestVersion, currentVersion) > 0;

            return new SourceResult(repository, latest, available, url, true);
        }
        catch
        {
            return new SourceResult(repository, null, false, page, false);
        }
    }

    private static int[]? ParseVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = VersionPattern.Match(value.Trim());
        if (!match.Success) return null;

        return new[]
        {
            int.Parse(match.Groups[1].Value),
            int.Parse(match.Groups[2].Value),
            int.Parse(match.Groups[3].Value),
        };
    }

    private static int Compare(int[] left, int[] right)
    {
        for (var i = 0; i < 3; i++)
        {
            if (left[i] != right[i])
                return left[i].CompareTo(right[i]);
        }

        return 0;
    }
}