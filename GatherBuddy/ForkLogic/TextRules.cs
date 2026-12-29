#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace GatherBuddy.ForkLogic;

public static class TextRules
{
    private static readonly Regex ChatTag    = new(@"^\[GatherBuddy(Reborn)?\]\s*");
    private static readonly Regex LeadingTag = new(@"^\[[^\]]*\]\s*");

    public static string? RunLabel(IReadOnlyList<string> lists)
        => lists.Count switch
        {
            0 => null,
            1 => lists[0],
            2 => $"{lists[0]} + {lists[1]}",
            _ => $"{lists[0]} + {lists.Count - 1} more",
        };

    public static string PolicyReset(int options, IReadOnlyList<string> changed, IReadOnlyList<string> missing, IReadOnlyList<string> refused)
    {
        var text = changed.Count == 0
            ? $"Settings already match the policy ({options} checked)."
            : $"Settings reset to the policy: {changed.Count} changed ({string.Join(", ", changed)}).";
        if (missing.Count > 0)
            text += $" Not found in this version: {string.Join(", ", missing)}.";
        if (refused.Count > 0)
            text += $" Not applied, since the setting does not take the value: {string.Join(", ", refused)}.";
        return text;
    }

    public const string Crafting  = "Crafting";
    public const string Gathering = "Gathering";
    public const string BuyList   = "Buy list";

    public static (string Header, List<string> Fish)? AutoHookCastInstead(IEnumerable<string> noted)
    {
        var fish = noted.Distinct().ToList();
        return fish.Count == 0 ? null : ($"AutoHook did not cast for {fish.Count} fish, so GatherBuddy cast instead:", fish);
    }

    public static (string Header, List<string> Fish)? ReleasedBelowMinimum(IEnumerable<(string Fish, int Minimum)> released)
    {
        var catches = released.ToList();
        var fish    = catches.GroupBy(c => c.Fish).Select(g => $"{g.Key} x{g.Count()} (minimum {g.Max(c => c.Minimum)})").ToList();
        return fish.Count == 0 ? null : ($"{catches.Count} catch(es) came in below the collectable minimum and were released:", fish);
    }

    // a crafting run that stops short of what it needs pauses; one button per part goes on without the rest
    public const string Retainers     = "Retainers";
    public const string SkipRetainers = "Skip Retainers (fork)";
    public const string SkipBuying    = "Skip Buying (fork)";
    public const string SkipGathering = "Skip Gathering (fork)";
    public const string Crafts        = "Crafts";
    public const string LeaveOut      = "Leave Them Out (fork)";

    // before setting out, the run found crafts the character cannot start for a reason no run can change
    public static string CannotMake(int count)
        => $"[GatherBuddy] This crafting run has {count} craft(s) it cannot make, each listed below with the reason. Fix the cause and press "
         + $"Resume to check again, or press {LeaveOut} in the Craft Status window to go on without them (fork).";

    public static string CannotMakeReason(int count)
        => $"{count} craft(s) the run cannot make. Fix the cause and press Resume, or {LeaveOut}.";

    public static string MissingAtCraft(string item, string missing)
        => $"[GatherBuddy] '{item}' is missing {missing}. Get it and press Resume to craft it, or press {LeaveOut} in the Craft Status "
         + "window to skip it and whatever else needs it (fork).";

    public static string MissingAtCraftReason(string item, string missing)
        => $"'{item}' is missing {missing}. Get it and press Resume, or {LeaveOut}.";

    // a list's quantity counts crafts; a recipe that yields more than one shows what the crafts come to
    public static string? Yield(int crafts, int perCraft)
        => perCraft > 1 ? $"\u2192 {crafts * perCraft}" : null;

    public static string YieldTip(int crafts, int perCraft)
        => $"Quantity counts crafts. This recipe yields {perCraft} per craft, so {crafts} craft(s) give {crafts * perCraft} items.";

    public static string HqOutcome(string item, bool hq, bool oncePerDay, string reset)
        => hq ? $"{item}: HQ" : $"{item}: NQ, counts as done {(oncePerDay ? $"until {reset}" : "for this run")}";

    public static string StoppedShort(string part, string? why, string run = Crafting)
    {
        var (what, resume, button, next) = Part(part);
        if (part == BuyList && run == Gathering)
            next = "gather them instead";
        return $"[GatherBuddy] {what} for this {RunName(run)} run stopped: {Why(why)}. Fix the cause and press Resume to "
          + $"{resume}, or press {button} in the {RunWindow(run)} to {next} (fork).";
    }

    // nothing is bought here: before setting out, the run found materials no part of it can get
    public static string CannotGet(int count)
        => $"[GatherBuddy] This crafting run needs {count} material(s) it cannot get itself, each listed below with the reason. Get them "
         + $"and press Resume, or press {SkipBuying} in the Craft Status window to go on without them (fork).";

    public static string CannotGetReason(int count)
        => $"{count} material(s) the run cannot get itself. Get them and press Resume, or {SkipBuying}.";

    public static string RunName(string run)
        => run switch
        {
            Gathering => "gathering",
            BuyList   => "buy",
            _         => "crafting",
        };

    private static string RunWindow(string run)
        => run switch
        {
            Gathering => "Auto-Gather page",
            BuyList   => "Vendor Buy List window",
            _         => "Craft Status window",
        };

    // a whole gathering or buy run pausing, where nothing comes after to skip to
    public static string RunStopped(string run, string? why)
        => $"[GatherBuddy] This {RunName(run)} run stopped: {Why(why)}. Fix the cause and press Resume in the {RunWindow(run)} to "
         + $"{Verb(run)} the rest, or {(run == Gathering ? "press Pause Auto-Gather" : "press Stop")} there to end the run (fork).";

    private static string Verb(string run)
        => run switch
        {
            Gathering => "gather",
            BuyList   => "buy",
            _         => "craft",
        };

    public static string StoppedShortReason(string part, string? why)
    {
        var (what, resume, button, _) = Part(part);
        return $"{what} stopped: {Why(why)}. Fix the cause and press Resume to {resume}, or {button}.";
    }

    private static (string What, string Resume, string Button, string Next) Part(string part)
        => part switch
        {
            BuyList   => ("Buying", "buy the rest", SkipBuying, "go on to gathering and crafting without them"),
            Retainers => ("Taking from your retainers", "try again", SkipRetainers, "go on without them"),
            _         => ("Gathering", "gather the rest", SkipGathering, "craft with what is here"),
        };

    // a chat line quoted as the reason inside another line: its own tag and its "(fork)" would read twice
    public static string? AsReason(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        var text = line.Trim();
        while (text.StartsWith('[') && text.IndexOf(']') is var end and > 0)
            text = text[(end + 1)..].TrimStart();
        if (text.EndsWith("(fork).", StringComparison.Ordinal))
            text = text[..^7];
        else if (text.EndsWith("(fork)", StringComparison.Ordinal))
            text = text[..^6];
        text = text.Trim().TrimEnd('.');
        return text.Length == 0 ? null : text;
    }

    private static string Why(string? why)
        => string.IsNullOrWhiteSpace(why) ? "it could not go on" : why.Trim().TrimEnd('.');

    private static readonly string[] Kinds = [Crafting, Gathering, BuyList];

    // a crafting list and its generated buy list share a name, so the label says which kind of run it is
    public static string? KindLabel(string kind, string? name)
        => string.IsNullOrWhiteSpace(name) ? null : $"{kind}: {ShownLabel(name)}";

    public static string DividerStart(string label)
        => $"[GatherBuddy] ======== {label} STARTED (fork) ========";

    public static string DividerEnd(string label)
        => $"[GatherBuddy] ======== {label} ENDED (fork) ========";

    public static string KindOfVerb(string verb)
        => verb switch
        {
            "gathered" => Gathering,
            "bought"   => BuyList,
            _          => Crafting,
        };

    // the label goes after the plugin's own tag; a line that already names the list is left alone
    public static string WithRunLabel(string message, string? label)
    {
        if (string.IsNullOrEmpty(label) || message.Contains(label, StringComparison.Ordinal))
            return message;

        var shown = ShownLabel(label);
        var name  = Kinds.Select(k => $"{k}: ").FirstOrDefault(p => shown.StartsWith(p, StringComparison.Ordinal)) is { } kind ? shown[kind.Length..] : shown;
        if (message.Contains($"[{shown}]", StringComparison.Ordinal) || message.Contains(name, StringComparison.Ordinal))
            return message;

        var tag = ChatTag.Match(message);
        return tag.Success ? $"{tag.Value.TrimEnd()} [{shown}] {message[tag.Length..]}" : $"[{shown}] {message}";
    }

    // a generated buy list is named "[gbr-lists] ..."; in brackets of its own that read as "[[gbr-lists] ...]"
    public static string ShownLabel(string label)
        => LeadingTag.Replace(label, "") is { Length: > 0 } rest ? rest : label;

    public static string Tagged(string message)
        => ChatTag.IsMatch(message) || message.StartsWith('[') ? message : $"[GatherBuddy] {message}";

    public static string Capitalized(string name)
        => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];

    public static IEnumerable<string> ListLines(string header, IReadOnlyList<string> items, int max = int.MaxValue, string? footer = null)
    {
        yield return header.EndsWith(':') ? $"[GatherBuddy] {header[..^1]} (fork):" : $"[GatherBuddy] {header} (fork)";
        foreach (var item in items.Take(max))
            yield return $"    - {item}";
        if (items.Count > max)
            yield return $"    - and {items.Count - max} more";
        if (footer != null)
            yield return $"    {footer}";
    }

    public static string Brief(IReadOnlyList<string> names, int shown = 5)
        => string.Join(", ", names.Take(shown)) + (names.Count > shown ? $" and {names.Count - shown} more" : "");

    public static string FirstLine(string? reason, int limit = 90)
    {
        var line = (reason ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "unknown";
        return line.Length > limit ? line[..(limit - 3)] + "..." : line;
    }

    // NoSolution is the solver's answer for one recipe and one set of stats; anything else is the solver failing.
    public static bool IsNoSolution(string? reason)
        => reason?.Contains("NoSolution") == true;

    /// <summary>The attention file's lines after a source sets or clears its note; null when nothing changes.</summary>
    public static List<string>? WithNote(IEnumerable<string> lines, string source, string? note)
    {
        var kept = lines.Where(l => l.Trim().Length > 0).ToList();
        var mine = kept.FindIndex(l => l.StartsWith(source + ":"));
        if ((note != null) == (mine >= 0))
            return null;

        if (mine >= 0)
            kept.RemoveAt(mine);
        else
            kept.Add($"{source}: {note}");
        return kept;
    }

    public const int FilesNoteMost = 500;

    private const string FilesLead = "the plugin could not take or keep its settings or lists as saved";

    private static readonly Regex FilesMore = new(@"; and (\d+) more since, the last on .*$");

    /// <summary>The attention file's lines after one more problem with the plugin's files; null when the note tells it already.</summary>
    public static List<string>? WithFilesProblem(IEnumerable<string> lines, string source, string problem, DateTime when)
    {
        var kept = lines.Where(l => l.Trim().Length > 0).ToList();
        var line = FirstLine(problem, 300);
        var told = line.EndsWith("...") ? line : line.TrimEnd('.');
        var time = when.ToString("MMM d 'at' h:mm tt", CultureInfo.InvariantCulture);
        var mine = kept.FindIndex(l => l.StartsWith(source + ":"));
        if (mine < 0)
        {
            kept.Add($"{source}: {FilesLead}. {time}: {told}");
            return kept;
        }

        var standing = kept[mine];
        if (standing.EndsWith($": {told}") || standing.Contains($": {told}; "))
            return null;

        var more = FilesMore.Match(standing);
        if (more.Success || standing.Length + 2 + time.Length + 2 + told.Length > FilesNoteMost)
        {
            var count = more.Success && int.TryParse(more.Groups[1].Value, out var counted) ? counted + 1 : 1;
            kept[mine] = $"{(more.Success ? standing[..more.Index] : standing)}; and {count} more since, the last on {time}: {told}";
        }
        else
        {
            kept[mine] = $"{standing}; {time}: {told}";
        }

        return kept;
    }
}
