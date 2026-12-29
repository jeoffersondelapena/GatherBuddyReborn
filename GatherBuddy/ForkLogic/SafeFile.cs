#nullable enable
using System;
using System.IO;
using System.Threading;

namespace GatherBuddy.ForkLogic;

// Two game windows share the plugin's files. A file is written beside itself and swapped in, so the other window
// never reads half of one, and a read that collides with a write is tried again.
public static class SafeFile
{
    public static void Write(string path, string text)
    {
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllText(temp, text);
            File.Move(temp, path, true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception)
            {
            }

            throw;
        }
    }

    // between the two renames of upstream's write the file is gone and its backup is there
    public static bool AwaitSwap(string path, string backup, int attempts = 5, int waitMs = 100)
    {
        for (var attempt = 1; attempt < attempts && !File.Exists(path) && File.Exists(backup); attempt++)
            Thread.Sleep(waitMs);

        return File.Exists(path);
    }

    public static string ReadSwapped(string path, string backup, int attempts = 5, int waitMs = 100)
    {
        for (var attempt = 1;; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception e) when (attempt < attempts && (e is IOException or UnauthorizedAccessException) && (File.Exists(path) || File.Exists(backup)))
            {
                Thread.Sleep(waitMs);
            }
        }
    }

    public static string KeepCopy(string folder, string stem, string text, DateTime now)
    {
        foreach (var old in Directory.GetFiles(folder, $"{stem}-*.json"))
        {
            if (File.ReadAllText(old) == text)
                return old;
        }

        var path = Path.Combine(folder, $"{stem}-{now:yyyyMMdd-HHmmss}.json");
        File.WriteAllText(path, text);
        return path;
    }

    public static string Read(string path, int attempts = 5, int waitMs = 100)
    {
        for (var attempt = 1;; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (attempt < attempts && File.Exists(path))
            {
                Thread.Sleep(waitMs);
            }
        }
    }
}
