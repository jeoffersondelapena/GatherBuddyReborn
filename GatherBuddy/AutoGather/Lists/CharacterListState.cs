using System;
using System.Collections.Generic;
using System.IO;
using GatherBuddy.ForkLogic;
using GatherBuddy.Helpers;

namespace GatherBuddy.AutoGather.Lists;

// Fork only. On/off is per character: two game windows share one list file.
public static class CharacterListState
{
    private static (string Key, string Text)? _lastWritten;

    public static string? Key()
    {
        var key = ForkLog.CharacterKey();
        return key == ForkLog.NoCharacter ? null : key;
    }

    public static string KeyOf(AutoGatherList list)
        => ListStateRules.KeyOf(list.FolderPath, list.Name);

    private static string PathFor(string key)
        => Path.Combine(Dalamud.PluginInterface.ConfigDirectory.FullName, $"gather-state-{key}.json");

    public static Dictionary<string, ListStateRules.Entry> Load(string key, bool told = true)
    {
        var path = PathFor(key);
        try
        {
            if (File.Exists(path))
                return ListStateRules.Deserialize(SafeFile.Read(path));
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Warning($"[CharacterListState] {path} unreadable, kept as .unreadable and starting with every list off: {e.Message}");
            var copied = true;
            try
            {
                File.Copy(path, path + ".unreadable", true);
            }
            catch (Exception)
            {
                copied = false;
            }

            // the file's name holds the character's key, so the note leaves it out
            if (told)
                global::GatherBuddy.Config.Settings.ConfigStore.Report($"A character's file of list switches could not be read ({e.GetType().Name}), so every list "
                  + $"starts off for that character{(copied ? "; the file is kept beside it as .unreadable" : "")}.");
        }

        return new();
    }

    // A reset of the generated lists clears every character's choices for them, logged in or not, as the list generator's write does.
    public static void ForgetEverywhere(IReadOnlySet<string> keys)
    {
        foreach (var path in Directory.GetFiles(Dalamud.PluginInterface.ConfigDirectory.FullName, "gather-state-*.json"))
        {
            var key   = Path.GetFileNameWithoutExtension(path)["gather-state-".Length..];
            var state = Load(key, false);
            if (ListStateRules.Forget(state, keys))
                Save(key, state);
        }
    }

    public static void Save(string key, Dictionary<string, ListStateRules.Entry> state)
    {
        try
        {
            var text = ListStateRules.Serialize(state);
            if (_lastWritten is { } last && last.Key == key && last.Text == text)
                return;

            SafeFile.Write(PathFor(key), text);
            _lastWritten = (key, text);
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Warning($"[CharacterListState] state file not saved: {e.Message}");
        }
    }
}
