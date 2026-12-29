using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using GatherBuddy.ForkLogic;

namespace GatherBuddy.Helpers;

// Fork only. XIV Helper repeats each line of its attention file in chat every half hour, so a problem lives there until it is gone.
public static class DoctorNote
{
    private const string Source      = "GatherBuddyReborn crafting";
    private const string FilesSource = "GatherBuddyReborn settings";
    private const string Reader      = "XIVHelper";

    private const int Tries  = 10;
    private const int WaitMs = 50;

    private static readonly object Lock = new();

    public static string Brief(string? reason)
        => TextRules.FirstLine(reason);

    public static void Set(string? note)
        => Change(lines => TextRules.WithNote(lines, Source, note));

    // nothing clears this note: the file stays as it is whether or not the note was read
    public static void Files(string problem)
    {
        var when = DateTime.Now;
        Change(lines => TextRules.WithFilesProblem(lines, FilesSource, problem, when));
    }

    private static void Change(Func<string[], List<string>?> change)
    {
        try
        {
            var configs = Dalamud.PluginInterface.ConfigDirectory.Parent;
            if (configs == null)
                return;

            var path = Path.Combine(configs.FullName, Reader, "attention.txt");
            lock (Lock)
            {
                if (change(Lines(path)) == null)
                    return;

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // read, changed and written as one step under the lock file XIV Helper takes for its own changes
                using var held = Hold(path + ".lock");
                var kept = change(Lines(path));
                if (kept == null)
                    return;

                if (kept.Count > 0)
                    Write(path, string.Join(Environment.NewLine, kept) + Environment.NewLine);
                else if (File.Exists(path))
                    File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Warning($"[DoctorNote] attention file not updated: {ex.Message}");
        }
    }

    private static string[] Lines(string path)
        => File.Exists(path) ? SafeFile.Read(path).Replace("\r", "").Split('\n') : [];

    // a note written without the lock beats a note not written
    private static FileStream? Hold(string path)
    {
        for (var attempt = 1; attempt <= Tries; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(WaitMs);
            }
        }

        GatherBuddy.Log.Warning("[DoctorNote] the attention file's lock was not free for half a second; writing without it");
        return null;
    }

    private static void Write(string path, string text)
    {
        for (var attempt = 1;; attempt++)
        {
            try
            {
                SafeFile.Write(path, text);
                return;
            }
            catch (Exception e) when (attempt < Tries && (e is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(WaitMs);
            }
        }
    }
}
