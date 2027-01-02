using System.Reflection;
using System.Text.RegularExpressions;

namespace Daqifi.Core.Tests.Build;

/// <summary>
/// Core reads the text of boards, drivers and files, which is the same in every country. A pattern that
/// ignores case takes the rules for that from the language of the computer, unless it says otherwise. In
/// Turkish, <c>i</c> and <c>I</c> are two letters, so <c>VID_</c> does not find <c>Vid_</c> there.
/// </summary>
public class RegexCultureTests
{
    private const BindingFlags OwnStatics =
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    [Fact]
    public void Patterns_that_ignore_case_do_not_depend_on_the_language_of_the_computer()
    {
        var types = typeof(Daqifi.Core.Device.DaqifiDevice).Assembly.GetTypes()
            .Where(type => !type.ContainsGenericParameters).ToList();
        var fields = types
            .SelectMany(type => type.GetFields(OwnStatics))
            .Where(field => field.FieldType == typeof(Regex))
            .Select(field => (Name: $"{field.DeclaringType}.{field.Name}", Regex: (Regex)field.GetValue(null)!));
        var generated = types
            .SelectMany(type => type.GetMethods(OwnStatics))
            .Where(method => method.IsDefined(typeof(GeneratedRegexAttribute)))
            .Select(method => (Name: $"{method.DeclaringType}.{method.Name}", Regex: (Regex)method.Invoke(null, null)!));
        var ignoringCase = fields.Concat(generated)
            .Where(pattern => pattern.Regex.Options.HasFlag(RegexOptions.IgnoreCase)).ToList();

        Assert.NotEmpty(ignoringCase);
        Assert.Empty(ignoringCase
            .Where(pattern => !pattern.Regex.Options.HasFlag(RegexOptions.CultureInvariant))
            .Select(pattern => pattern.Name));
    }
}
