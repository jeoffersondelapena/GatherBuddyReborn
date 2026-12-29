using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

public class SettingNodesTests
{
    private static readonly string[] Source = File.ReadAllLines(SourcePath());

    private static string SourcePath([CallerFilePath] string here = "")
        => Path.Combine(Path.GetDirectoryName(here)!, "..", "GatherBuddy", "Config", "Configuration.cs");

    private const string Lead = @"^\s*(\[[^\]]*\]\s*)*";

    private static bool Declares(string line)
        => Regex.IsMatch(line, $@"{Lead}(public|private|internal|protected)\s") || line.Trim() is "{" or "}";

    private static List<string> WithAttributes(int at)
    {
        var lines = new List<string> { Source[at] };
        for (var i = at - 1; i >= 0 && !Declares(Source[i]); i--)
            lines.Add(Source[i]);
        return lines;
    }

    private static string? Named(IEnumerable<string> lines, string attribute)
        => lines.Select(l => Regex.Match(l, $@"\[{attribute}\(""([^""]+)""[,)]")).FirstOrDefault(m => m.Success)?.Groups[1].Value;

    private static bool LeftOut(IEnumerable<string> lines)
        => lines.Any(l => Regex.IsMatch(l, @"\[(NotSetting|JsonIgnore)\b"));

    private static int Property(string type, string name)
        => Array.FindIndex(Source, l => Regex.IsMatch(l, $@"{Lead}public\s+{type}\s+{name}\s*\{{\s*get;\s*set;"));

    private static string? PathOf(string member)
    {
        var at = Property(@"[\w<>\[\],.? ]+", member);
        if (at < 0 || LeftOut(WithAttributes(at)))
            return null;

        if (Named(WithAttributes(at), "Node") is { } node)
            return Source.Any(l => Named([l], "ConfigNode") == node) ? $"{node}.{member}" : null;

        var owner = Array.FindLastIndex(Source, at, l => Regex.IsMatch(l, $@"{Lead}public\s+(partial\s+)?class\s"));
        var type = owner < 0 ? "Configuration" : Regex.Match(Source[owner], @"class\s+(\w+)").Groups[1].Value;
        var held = type == "Configuration" ? -1 : Property($@"([\w.]+\.)?{type}", @"\w+");
        if (held < 0 || LeftOut(WithAttributes(held)))
            return null;

        return Named(WithAttributes(owner), "ConfigNode") is { } nested ? $"{nested}.{member}" : null;
    }

    [Theory]
    [InlineData("VulcanBuyBeforeGathering", "vulcan.VulcanBuyBeforeGathering")]
    [InlineData("VulcanBuyEverythingSold", "vulcan.VulcanBuyEverythingSold")]
    [InlineData("SprintWhenWalking", "general.SprintWhenWalking")]
    [InlineData("DarkMatterOnly", "vulcan.repair.DarkMatterOnly")]
    [InlineData("RepairAfterRun", "vulcan.repair.RepairAfterRun")]
    [InlineData("AfterRunThreshold", "vulcan.repair.AfterRunThreshold")]
    public void A_fork_setting_keeps_its_place_in_the_settings_file(string member, string path)
        => Assert.Equal(path, PathOf(member));

    [Fact]
    public void An_upstream_setting_is_found_the_same_way()
    {
        Assert.Equal("vulcan.VulcanExecutionDelayMs", PathOf("VulcanExecutionDelayMs"));
        Assert.Equal("vulcan.repair.RepairThreshold", PathOf("RepairThreshold"));
        Assert.Null(PathOf("NoSuchSetting"));
    }
}
