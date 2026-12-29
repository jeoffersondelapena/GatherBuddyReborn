using Dalamud.Interface;
using GatherBuddy.Gui;
using RebornMaterial;

namespace GatherBuddy.RebornUI;

// fork: the fork's own page among upstream's settings pages
internal sealed partial class GatherBuddySettings
{
    public const string ForkPageId = "settings_fork";

    private const string ForkLabel = "Fork settings";
    private const string ForkDescription = "Runs, repairs and buttons the fork adds";

    private static M3SettingsPage BuildForkPage()
        => new(ForkPageId, ForkLabel, FontAwesomeIcon.CodeBranch, ForkDescription,
            new M3SettingsGroup("fork_runs", "Runs", FontAwesomeIcon.Route, null,
                Custom("Buy From Vendors master switch vendor run fork", ForkSettingsPage.DrawBuyBeforeGathering),
                Toggle(() => Config.SprintWhenWalking),
                Custom("Summoning Bell retainer bell per character fork", ForkSettingsPage.DrawBellZone),
                Toggle(() => Config.VulcanRepairConfig.DarkMatterOnly),
                Nested(() => Config.VulcanRepairConfig.RepairAfterRun, Slider(() => Config.VulcanRepairConfig.AfterRunThreshold))),
            new M3SettingsGroup("fork_buttons", "Buttons", FontAwesomeIcon.HandPointer, null,
                Custom("Clear Green Marks Keep GC Mission Lists fork", ForkSettingsPage.DrawEverydayButtons),
                Custom("Reset generated lists Reset settings to policy fork", ForkSettingsPage.DrawResetButtons)),
            new M3SettingsGroup("fork_elsewhere", "Elsewhere", FontAwesomeIcon.MapSigns, "Also added by the fork, kept where they act",
                Custom("Skip Logged Items Skip Logged Recipes Skip Retainers Skip Buying Skip Gathering Retry skipped mount fork",
                    ForkSettingsPage.DrawElsewhere)));
}
