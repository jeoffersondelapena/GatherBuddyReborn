using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using GatherBuddy.Config.Settings;
using GatherBuddy.ForkLogic;
using GatherBuddy.Plugin;
using Newtonsoft.Json.Linq;

namespace GatherBuddy.Helpers;

// Fork only. The settings checker leaves policy-snapshot.json beside the config; one click applies those values again.
public static class PolicySettings
{
    private static string SnapshotPath => Path.Combine(Dalamud.PluginInterface.ConfigDirectory.FullName, "policy-snapshot.json");

    public static bool SnapshotExists => File.Exists(SnapshotPath);

    private enum Outcome
    {
        Missing,
        Refused,
        Same,
        Changed,
    }

    public static void Apply()
    {
        try
        {
            var snap    = JObject.Parse(File.ReadAllText(SnapshotPath));
            var options = snap["options"] as JObject ?? new JObject();
            var changed = new List<string>();
            var missing = new List<string>();
            var refused = new List<string>();
            foreach (var (key, value) in options)
            {
                if (value == null) continue;
                switch (TrySet(key, value))
                {
                    case Outcome.Changed: changed.Add(key); break;
                    case Outcome.Missing: missing.Add(key); break;
                    case Outcome.Refused: refused.Add(key); break;
                }
            }

            GatherBuddy.Config.Save();
            var text = TextRules.PolicyReset(options.Count, changed, missing, refused);
            Communicator.Print(text);
            GatherBuddy.Log.Information($"[PolicySettings] {text}");
        }
        catch (Exception ex)
        {
            Communicator.PrintError($"Settings could not be reset: {ex.Message}");
            GatherBuddy.Log.Error($"[PolicySettings] Reset failed: {ex}");
        }
    }

    // "AutoGatherConfig.DoRepair" walks the config's properties; only what upstream's store keeps is reset, since anything else would never be saved
    private static Outcome TrySet(string path, JToken value)
    {
        object owner = GatherBuddy.Config;
        var parts = path.Split('.');
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var next = owner.GetType().GetProperty(parts[i], BindingFlags.Public | BindingFlags.Instance)?.GetValue(owner);
            if (next == null) return Outcome.Missing;
            owner = next;
        }

        var prop = owner.GetType().GetProperty(parts[^1], BindingFlags.Public | BindingFlags.Instance);
        if (prop == null || !prop.CanWrite || SettingOf(prop) is not { } setting) return Outcome.Missing;

        object wanted;
        try
        {
            var target = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            wanted = target.IsEnum ? Enum.Parse(target, value.ToString()) : Convert.ChangeType(value.ToObject<object>(), target)!;
        }
        catch (Exception)
        {
            return Outcome.Refused;
        }

        var store = GatherBuddy.ConfigStore;
        if (Equals(prop.GetValue(owner), wanted) && store.OverrideOwner(setting) == null) return Outcome.Same;
        if (!Equals(ConfigValidation.Validate(setting, wanted, out var valid), wanted) || !valid) return Outcome.Refused;
        store.Set(setting, wanted);
        return Outcome.Changed;
    }

    private static ConfigSetting? SettingOf(PropertyInfo prop)
    {
        foreach (var setting in ConfigSchema.AllSettings)
            if (setting.Member.DeclaringType == prop.DeclaringType && setting.Member.Name == prop.Name)
                return setting;

        return null;
    }
}
