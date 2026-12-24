using System.Text.RegularExpressions;
using Daqifi.Core.Tests.TestSupport;

namespace Daqifi.Core.Tests.Build;

/// <summary>
/// Keeps <c>AGENTS.md</c> true: a path or section it names must exist, and it must stay short
/// enough to be read whole.
/// </summary>
/// <remarks>
/// The rule file it replaced sent readers to a folder that did not exist, and nothing noticed.
/// </remarks>
public partial class AgentGuideTests
{
    /// <summary>A longer guide is not read. Move detail to the file that owns it, and link to it.</summary>
    private const int MaximumLines = 120;

    private static string Guide => ReadRepositoryFile("AGENTS.md");

    [Fact]
    public void EveryPathNamedInTheGuide_Exists()
    {
        var paths = PathInBackticks().Matches(Guide).Select(match => match.Groups["path"].Value).ToList();

        Assert.NotEmpty(paths);
        Assert.All(paths, path => Assert.True(Exists(path), $"AGENTS.md names {path}, which does not exist."));
    }

    [Fact]
    public void EveryLinkInTheGuide_LeadsToAFileAndASectionThatExist()
    {
        var links = LocalLink().Matches(Guide).ToList();

        Assert.NotEmpty(links);
        Assert.All(links, link =>
        {
            var path = link.Groups["path"].Value;
            Assert.True(Exists(path), $"AGENTS.md links to {path}, which does not exist.");

            var section = link.Groups["section"];
            Assert.True(
                !section.Success || SectionsOf(path).Contains(section.Value),
                $"AGENTS.md links to {path}#{section.Value}, and {path} has no such section.");
        });
    }

    [Fact]
    public void Guide_StaysShort() =>
        Assert.InRange(Guide.Split('\n').Length, 1, MaximumLines);

    [Fact]
    public void ClaudeFile_OnlyImportsTheGuide() =>
        Assert.Equal("@AGENTS.md", ReadRepositoryFile("CLAUDE.md").Trim());

    private static string ReadRepositoryFile(string path) =>
        File.ReadAllText(Path.Combine(RepositoryRoot.FullPath, path));

    private static bool Exists(string path) => Path.Exists(Path.Combine(RepositoryRoot.FullPath, path));

    /// <summary>The names GitHub gives to the headings of a file, for a link to jump to.</summary>
    private static HashSet<string> SectionsOf(string path) =>
        Heading().Matches(ReadRepositoryFile(path))
            .Select(match => NotInASectionName()
                .Replace(match.Groups["text"].Value.Trim().ToLowerInvariant(), string.Empty)
                .Replace(' ', '-'))
            .ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"`(?<path>(?:src|docs|scripts)/[^\s`]*)`")]
    private static partial Regex PathInBackticks();

    [GeneratedRegex(@"\]\((?!https?:)(?<path>[^)#]+)(?:#(?<section>[^)]+))?\)")]
    private static partial Regex LocalLink();

    [GeneratedRegex(@"^#+ (?<text>.+)$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"[^\w\- ]")]
    private static partial Regex NotInASectionName();
}
