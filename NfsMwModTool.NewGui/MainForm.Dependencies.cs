namespace NfsMwModTool.NewGui;

internal sealed partial class MainForm
{
    private sealed record DependencyStep(string Status, string Hint, string Label, string Icon, Action Run);

    private static bool MissingLoader(string issue) =>
        issue.StartsWith("This mod requires an ASI loader, but dinput8.dll is missing.", StringComparison.OrdinalIgnoreCase)
        || issue.StartsWith("This mod contains an ASI plugin, but dinput8.dll is missing.", StringComparison.OrdinalIgnoreCase);

    private static bool MissingUnlimiter(string issue) =>
        issue.StartsWith(@"This mod contains scripts\UnlimiterData, but NFSMWUnlimiter.asi is not active.", StringComparison.OrdinalIgnoreCase);

    private static bool MissingTexWizard(string issue) =>
        issue.StartsWith("TexWizard 1.2 for Most Wanted is required.", StringComparison.Ordinal);

    internal static RecommendedMod? RequiredHomeMod(IReadOnlyList<string> issues)
    {
        if (issues.Any(issue => !MissingLoader(issue) && !MissingUnlimiter(issue)
                && !MissingTexWizard(issue) && !IsReplacementConflict(issue))) return null;
        // Unlimiter can supply dinput8.dll itself. Recheck before offering a second mod.
        if (issues.Any(MissingUnlimiter)) return RecommendedMods.Unlimiter;
        if (issues.Any(MissingLoader)) return RecommendedCatalog.Value.Single(mod => mod.Id == "widescreen-fix");
        return issues.Any(MissingTexWizard) ? RecommendedMods.TexWizard : null;
    }

    internal static bool MatchesDependency(ModManagerEntry entry, RecommendedMod mod)
    {
        if (entry.IsHistory) return false;
        var name = entry.Name;
        return name.Equals(mod.Name, StringComparison.OrdinalIgnoreCase)
            || name.Equals(Path.GetFileNameWithoutExtension(mod.Plugin), StringComparison.OrdinalIgnoreCase)
            || (mod.Id is "widescreen-fix" or "mwfixes" && !string.IsNullOrWhiteSpace(entry.TransactionPath)
                && HasGamePlugin(Path.Combine(entry.TransactionPath, "after"), mod.Plugin))
            || mod == RecommendedMods.Unlimiter && (name.Equals("Unlimiter", StringComparison.OrdinalIgnoreCase)
                || name.Equals("NFSMW Unlimiter", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("NFSMW.Unlimiter.v", StringComparison.OrdinalIgnoreCase));
    }

    private DependencyStep? HomeDependency(IReadOnlyList<string> issues)
    {
        if (RequiredHomeMod(issues) is not { } mod) return null;
        var loader = mod.Id == "widescreen-fix";
        var name = mod == RecommendedMods.Unlimiter ? "Unlimiter" : loader ? "Widescreen Fix" : "TexWizard";
        var status = loader ? T("Моду нужен загрузчик ASI. Он входит в Widescreen Fix.",
                "This mod needs an ASI loader. Widescreen Fix includes one.")
            : T($"Для этого мода нужен {name}.", $"This mod needs {name}.");
        var recheck = T("После этого проверим ваш мод ещё раз.", "We’ll recheck your mod afterwards.");
        var current = string.Equals(_modsLoadedForGamePath, NormalizeGamePath(_gamePath), StringComparison.OrdinalIgnoreCase);
        if (current && _modsLoadError.Length > 0)
            return new(status, T("Не удалось проверить установленные моды.", "Could not check installed mods."),
                T("Проверить снова", "Check again"), "rotate-ccw", () => _ = RefreshManagedModsAsync(force: true));

        var entry = current ? _managedMods.FirstOrDefault(item => MatchesDependency(item, mod)) : null;
        var fusion = loader && HasGamePlugin(_gamePath, "NFSMostWanted.FusionFix.asi");
        var present = HasGamePlugin(_gamePath, mod.Plugin);
        if (entry is { State: "disabled", CanEnable: true } && !present && !fusion)
            return new(T($"{name} уже установлен, но отключён.", $"{name} is installed but disabled."), recheck,
                T($"Включить {name}", $"Enable {name}"), "power",
                () => QueueManagedRowAction(entry, "enable", T("Включить", "Enable")));
        if (entry != null || present || fusion)
        {
            var recovery = entry?.IsRecovery == true;
            var hint = fusion ? T("Fusion Fix уже установлен. Проверьте его загрузчик ASI перед установкой других исправлений.",
                    "Fusion Fix is installed. Check its ASI loader before adding another fix.")
                : recovery ? T("Сначала восстановите файлы игры.", "Recover the game files first.")
                : entry?.State == "disabled" ? T($"{name} отключён. Откройте подробности мода, чтобы узнать причину.",
                    $"{name} is disabled. Open its details to see why it can’t be enabled.")
                : entry == null ? T($"Файлы {name} уже есть вне менеджера. Проверьте их по инструкции автора.",
                    $"{name} is already present outside the manager. Check the author’s setup instructions.")
                : T($"{name} числится установленным. Проверьте его файлы в «Моих модах».",
                    $"{name} is listed as installed. Check its files in My mods.");
            if (entry == null)
                return new(status, hint, T("Проверить снова", "Check again"), "rotate-ccw", RequestReadOnlyAnalysis);
            return new(status, hint, recovery ? T("Восстановление", "Recovery") : T("Мои моды", "My mods"),
                "package", () => OpenMods(recovery ? ManagedModsView.Recovery : ManagedModsView.Managed));
        }

        if (mod == RecommendedMods.Unlimiter)
            return new(status, T("Скачаем версию 4.0.1.1337. Вы сами выберете параметры и подтвердите установку.",
                    "We’ll download version 4.0.1.1337. You choose the options and confirm installation."),
                T("Настроить Unlimiter", "Set up Unlimiter"), "download", () => _ = InstallRecommendedModAsync(mod));
        return new(status, loader
                ? T("Установим поддержку широкого экрана и загрузчик. Затем проверим ваш мод ещё раз.",
                    "We’ll install widescreen support and the loader, then recheck your mod.")
                : T("Скачаем с GitHub и проверим SunSet ещё раз.", "We’ll download from GitHub and check SunSet again."),
            T($"Установить {name}", $"Install {name}"), "download", () => _ = InstallRecommendedModAsync(mod));
    }
}
