using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GatherBuddy.Config.Settings;

public static class ConfigFiles
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public static string BackupPath(string path)
        => Path.ChangeExtension(path, ".bak");

    public static string PreStandardPath(string path)
        => Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}.pre-standard.json");

    public static string StandardCopyPath(string path)
        => Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}.standard.json");

    public static string? RecoverFromDowngrade(string path, Func<string, bool> isStandard)
    {
        var copy = StandardCopyPath(path);
        if (!File.Exists(path) || !File.Exists(copy))
        {
            return null;
        }

        try
        {
            if (isStandard(File.ReadAllText(path)) || !isStandard(File.ReadAllText(copy)))
            {
                return null;
            }
        }
        catch (Exception)
        {
            return null;
        }

        var target = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}.downgrade-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        try
        {
            File.Move(path, target, true);
            File.Copy(copy, path, true);
            return target;
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"Could not restore {path} from {copy}: {e.Message}");
            ConfigStore.Report($"An older file replaced {Path.GetFileName(path)}, and what this version saved last could not be put back."); // fork
            return null;
        }
    }

    public static void WriteAtomic(string path, string text)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, text, Utf8);
            if (File.Exists(path))
            {
                File.Replace(temp, path, BackupPath(path), true);
            }
            else
            {
                File.Move(temp, path);
            }

            WriteStandardCopy(path, text);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception e)
                {
                    GatherBuddy.Log.Debug($"Could not delete {temp}: {e.Message}");
                }
            }
        }
    }

    private static void WriteStandardCopy(string path, string text)
    {
        var copy = StandardCopyPath(path);
        var temp = $"{copy}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, text, Utf8);
            File.Move(temp, copy, true);
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Debug($"Could not write {copy}: {e.Message}");
            try
            {
                File.Delete(temp);
            }
            catch (Exception)
            {
            }
        }
    }

    public static string? Quarantine(string path, bool keepOriginal = false)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var folder = Path.GetDirectoryName(path)!;
        var stem   = $"{Path.GetFileNameWithoutExtension(path)}.broken-{DateTime.Now:yyyyMMdd-HHmmss}";
        var target = Path.Combine(folder, $"{stem}.json");
        for (var n = 2; File.Exists(target); n++) // fork
        {
            target = Path.Combine(folder, $"{stem}-{n}.json");
        }

        try
        {
            if (keepOriginal)
            {
                File.Copy(path, target, true);
            }
            else
            {
                File.Move(path, target, true);
            }

            return target;
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"Could not keep a copy of {path} at {target}: {e.Message}");
            return null;
        }
    }

    public static void KeepPreStandardCopy(string path)
    {
        var target = PreStandardPath(path);
        if (!File.Exists(path) || File.Exists(target))
        {
            return;
        }

        try
        {
            File.Copy(path, target);
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"Could not keep a copy of {path} at {target}: {e.Message}");
        }
    }
}

public sealed class ConfigFileWriter(string path)
{
    private readonly Lock _lock = new();
    private string? _pending;
    private Task _task = Task.CompletedTask;
    private bool _running;

    public string Path { get; } = path;

    // fork: a caller that skips unchanged saves has to know when to write again
    private volatile bool _lastWriteFailed;

    public bool LastWriteFailed
        => _lastWriteFailed;

    public void Enqueue(string text)
    {
        lock (_lock)
        {
            _pending = text;
            if (_running)
            {
                return;
            }

            _running = true;
            _task = Task.Run(WriteLoop);
        }
    }

    public void WaitIdle(TimeSpan timeout)
    {
        Task task;
        lock (_lock)
        {
            task = _task;
        }

        try
        {
            task.Wait(timeout);
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"Waiting for {Path} to be written failed: {e.Message}");
        }
    }

    // fork: a write that meets the other window's read is made again
    private const int WriteTries   = 3;
    private const int WriteRetryMs = 300;

    private bool _toldFailing;

    private void WriteLoop()
    {
        var     failures = 0;
        string? again    = null;
        while (true)
        {
            string? text;
            lock (_lock)
            {
                if (_pending != null)
                    failures = 0;

                text     = _pending ?? again;
                _pending = null;
                if (text == null)
                {
                    _running = false;
                    return;
                }
            }

            try
            {
                ConfigFiles.WriteAtomic(Path, text);
                _lastWriteFailed = false;
                _toldFailing     = false;
                (failures, again) = (0, null);
            }
            catch (Exception e)
            {
                _lastWriteFailed = true;
                GatherBuddy.Log.Error($"Could not write {Path}: {e}");
                again = ++failures < WriteTries ? text : null;
                if (again != null)
                {
                    Thread.Sleep(WriteRetryMs);
                }
                else if (!_toldFailing)
                {
                    _toldFailing = true;
                    ConfigStore.Report($"{System.IO.Path.GetFileName(Path)} could not be written {WriteTries} times in a row, so its last change is not saved ({e.GetType().Name}).");
                }
            }
        }
    }
}
