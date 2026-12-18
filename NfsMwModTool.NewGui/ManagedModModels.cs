using System.Text.Json;

namespace NfsMwModTool.NewGui;

internal enum ManagedModsView
{
    Managed,
    Recovery,
    History,
    Recommended
}

internal enum ManagedModHealth
{
    Healthy,
    Drifted,
    Damaged,
    Unreadable,
    Legacy,
    NoChanges,
    Unknown
}

internal sealed record ModManagerEntry(
    string Id,
    string Name,
    string SourcePath,
    string GamePath,
    string TransactionPath,
    DateTimeOffset InstalledUtc,
    string Status,
    int DirectFiles,
    int DatabaseFiles,
    int RestorableFiles,
    bool HasMetadata,
    string State,
    bool CanRecover,
    IReadOnlyList<string> RecoveryIssues)
{
    public bool HasFileDrift { get; init; }
    public bool? BackendCanEnable { get; init; }
    public IReadOnlyList<string> EnableIssues { get; init; } = [];
    public string StateChangeIssue { get; init; } = "";
    public string HealthCode { get; init; } = "";
    public IReadOnlyList<string> HealthReasons { get; init; } = [];
    public IReadOnlyList<string>? BackendSupportedActions { get; init; }

    public ManagedModHealth Health => ResolveHealth(HealthCode, State, Status, HasMetadata,
        HasFileDrift, RestorableFiles, RecoveryIssues);

    public bool IsFileDrift => Health == ManagedModHealth.Drifted;
    public bool IsHistory => !HasMetadata || State.Equals("rolledback", StringComparison.OrdinalIgnoreCase);

    public string RemoveCommand => State.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)
        ? "recover"
        : !HasMetadata ? "rollback" : "remove";

    public bool IsRecovery => Health is ManagedModHealth.Damaged or ManagedModHealth.Unreadable
        or ManagedModHealth.Unknown;

    private bool SupportsAction(string action, bool fallback) => BackendSupportedActions is null
        ? fallback
        : BackendSupportedActions.Contains(action, StringComparer.OrdinalIgnoreCase);

    // Mirror only operations the CLI can safely perform for this record.
    // Old records without mod.json remain visible in History, but cannot use
    // managed-state transitions which require that metadata.
    public bool CanRemove => !IsRecovery && !IsFileDrift
        && (RestorableFiles > 0 || (Health == ManagedModHealth.NoChanges && BackendSupportedActions?.Contains("remove") == true))
        && SupportsAction(RemoveCommand, HasMetadata
            ? State.Equals("installed", StringComparison.OrdinalIgnoreCase)
                || State.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                || State.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)
            : State.Equals("legacy", StringComparison.OrdinalIgnoreCase)
                || State.Equals("installed", StringComparison.OrdinalIgnoreCase)
                || State.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                || State.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase));

    public bool CanDisable => HasMetadata && !IsRecovery && !IsFileDrift && RestorableFiles > 0
        && State.Equals("installed", StringComparison.OrdinalIgnoreCase)
        && SupportsAction("disable", true);

    public bool CanEnable => !IsRecovery && !IsFileDrift
        && SupportsAction("enable", BackendCanEnable
            ?? (HasMetadata && RestorableFiles > 0
                && (State.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                    || State.Equals("rolledback", StringComparison.OrdinalIgnoreCase))));

    public bool CanContinue => HasMetadata && !IsRecovery && !IsFileDrift
        && State.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)
        && SupportsAction("continue", true);

    public bool CanForget => !IsRecovery && !IsFileDrift
        && State.Equals("rolledback", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(TransactionPath)
        && SupportsAction("forget", true);

    public bool CanRunRecovery => IsRecovery && CanRecover && SupportsAction("recover", CanRecover);

    internal bool HasSameDetailsAs(ModManagerEntry other)
    {
        var comparable = other with
        {
            RecoveryIssues = RecoveryIssues,
            EnableIssues = EnableIssues,
            HealthReasons = HealthReasons,
            BackendSupportedActions = BackendSupportedActions
        };
        return this == comparable
            && RecoveryIssues.SequenceEqual(other.RecoveryIssues)
            && EnableIssues.SequenceEqual(other.EnableIssues)
            && HealthReasons.SequenceEqual(other.HealthReasons)
            && (BackendSupportedActions is null
                ? other.BackendSupportedActions is null
                : other.BackendSupportedActions is not null
                    && BackendSupportedActions.SequenceEqual(other.BackendSupportedActions));
    }

    public static ModManagerEntry FromJson(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new JsonException("The mods report contains a non-object entry.");

        var hasMetadata = GetBoolean(element, "HasMetadata");
        var state = GetString(element, "State", hasMetadata ? "unknown" : "legacy");
        var recoveryIssues = GetStringArray(element, "RecoveryIssues");
        return new ModManagerEntry(
            GetString(element, "Id", ""),
            GetString(element, "Name", "Без названия"),
            GetString(element, "SourcePath", ""),
            GetString(element, "GamePath", ""),
            GetString(element, "TransactionPath", ""),
            GetDateTimeOffset(element, "InstalledUtc"),
            GetString(element, "Status", "неизвестно"),
            GetInt32(element, "DirectFiles"),
            GetInt32(element, "DatabaseFiles"),
            GetInt32(element, "RestorableFiles"),
            hasMetadata,
            state,
            GetBoolean(element, "CanRecover"),
            recoveryIssues)
        {
            HasFileDrift = GetBoolean(element, "HasFileDrift"),
            EnableIssues = GetStringArray(element, "EnableIssues"),
            StateChangeIssue = GetString(element, "StateChangeIssue", ""),
            HealthCode = GetString(element, "Health", ""),
            HealthReasons = GetStringArray(element, "HealthReasons"),
            BackendSupportedActions = element.TryGetProperty("SupportedActions", out var actions)
                && actions.ValueKind == JsonValueKind.Array
                ? GetStringArray(element, "SupportedActions")
                : null,
            BackendCanEnable = element.TryGetProperty("CanEnable", out var canEnable)
                && canEnable.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? canEnable.GetBoolean()
                : null
        };
    }

    private static ManagedModHealth ResolveHealth(string healthCode, string state, string status,
        bool hasMetadata, bool hasFileDrift, int restorableFiles, IReadOnlyList<string> recoveryIssues)
    {
        if (!string.IsNullOrWhiteSpace(healthCode))
        {
            return healthCode.Trim().ToLowerInvariant() switch
            {
                "healthy" => ManagedModHealth.Healthy,
                "drifted" => ManagedModHealth.Drifted,
                "damaged" or "recovery-required" => ManagedModHealth.Damaged,
                "unreadable" => ManagedModHealth.Unreadable,
                "legacy" => ManagedModHealth.Legacy,
                "no-changes" => ManagedModHealth.NoChanges,
                _ => ManagedModHealth.Unknown
            };
        }

        // Keep older CLI builds compatible; new builds use the typed Health field.
        if (state.Equals("recovery-required", StringComparison.OrdinalIgnoreCase) || recoveryIssues.Count > 0
            || status.Contains("восстанов", StringComparison.OrdinalIgnoreCase)
            || status.Contains("поврежд", StringComparison.OrdinalIgnoreCase))
            return ManagedModHealth.Damaged;
        if (hasFileDrift) return ManagedModHealth.Drifted;
        if (!hasMetadata || state.Equals("legacy", StringComparison.OrdinalIgnoreCase))
            return ManagedModHealth.Legacy;
        if (restorableFiles == 0) return ManagedModHealth.NoChanges;
        if (state.Equals("installed", StringComparison.OrdinalIgnoreCase)
            || state.Equals("disabled", StringComparison.OrdinalIgnoreCase)
            || state.Equals("rolledback", StringComparison.OrdinalIgnoreCase)
            || state.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase))
            return ManagedModHealth.Healthy;
        return ManagedModHealth.Unknown;
    }

    private static string GetString(JsonElement element, string name, string fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    private static bool GetBoolean(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static int GetInt32(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : 0;

    private static DateTimeOffset GetDateTimeOffset(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.TryGetDateTimeOffset(out var result) ? result : DateTimeOffset.MinValue;

    private static IReadOnlyList<string> GetStringArray(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? "").ToArray()
            : [];
}

internal sealed record ManagedModActionOutcome(
    string Command,
    bool Success,
    bool RecoveryRequired,
    string State,
    string TransactionPath,
    IReadOnlyList<string> Messages,
    IReadOnlyList<string> Errors,
    int ExitCode,
    bool TimedOut,
    string Details,
    string OperationLogPath = "",
    (string Previous, string Current)? SavePathChange = null,
    IReadOnlyList<string>? RetainedFiles = null);

internal static class ManagedModsPolicy
{
    public static bool CanAdvanceInstallReview(bool hasAnalysis, bool blocked) => hasAnalysis && !blocked;

    public static string LocalizeBackendMessage(string message, bool english)
    {
        if (!english && message == "Enable NFSMW Unlimiter and its ASI loader before restoring this car.")
            return "Перед восстановлением машины включите NFSMW Unlimiter и загрузчик ASI.";
        if (message.StartsWith("Ed The Car Dealer registration is required", StringComparison.Ordinal))
            return english ? "This Ed The Car Dealer package isn’t supported. Choose a complete add-on or a version with a Binary installer."
                : "Этот пакет Ed The Car Dealer не поддерживается. Выберите полный архив Add-on или версию с установщиком Binary.";
        if (message.StartsWith("Ed The Car Dealer configuration", StringComparison.Ordinal))
            return english ? "Choose the matching car files and settings together."
                : "Файлы машины и её настройки должны относиться к одной модели. Выберите полную установку.";
        if (message.StartsWith("Car files already exist", StringComparison.Ordinal))
            return english ? "This car already has files in the game. Check My mods before installing it again."
                : "В игре уже есть файлы этой машины. Проверьте «Мои моды» перед повторной установкой.";
        if (!english && message.StartsWith("Register car with Binary: ", StringComparison.Ordinal))
            return "Автоматическая регистрация машины · " + message["Register car with Binary: ".Length..];
        if (message.StartsWith("Could not back up game saves.", StringComparison.Ordinal))
            return english ? "Could not back up your progress. Check save folder access and free disk space."
                : "Не удалось скопировать прогресс. Проверьте доступ к сохранениям и место на диске.";
        if (!english)
        {
            if (message.StartsWith("TexWizard 1.2 for Most Wanted is required", StringComparison.Ordinal))
                return "Для текстур SunSet нужен TexWizard 1.2 для Most Wanted.";
            if (message.StartsWith("TexWizard version", StringComparison.Ordinal))
                return "Версия TexWizard не распознана. Нужен TexWizard_MW.zip версии 1.2.";
            if (message.StartsWith("TexWizard.json", StringComparison.Ordinal))
                return "Настройки TexWizard повреждены. Восстановите TexWizard перед установкой SunSet.";
            if (message.StartsWith("SunSet is incomplete", StringComparison.Ordinal))
                return "В моде SunSet не хватает файлов. Выберите полный архив с шейдерами и текстурами.";
            if (message.StartsWith("Install TexWizard", StringComparison.Ordinal))
                return "Установите TexWizard и SunSet из отдельных архивов.";
            if (message.StartsWith("Binary targets dinput8.dll", StringComparison.Ordinal))
                return "Мод пытается заменить загрузчик dinput8.dll, но в архиве его нет. Проверьте, что скачали полную версию мода.";
            if (message.Contains("protected dinput8.dll", StringComparison.Ordinal))
                return "Установщик попытался изменить загрузчик dinput8.dll без разрешения. Установка остановлена.";
        }
        const string conflict = "Existing file differs: ";
        if (message.StartsWith(conflict, StringComparison.Ordinal))
        {
            var path = message[conflict.Length..].Replace(" (use --replace only when intentional)", "", StringComparison.Ordinal);
            return english ? $"A different version of {path} already exists. Review it before replacing files."
                : $"В игре уже есть другая версия файла {path}. Проверьте её перед заменой.";
        }
        if (english)
            return message
                .Replace("Игра уже запущена (speed.exe, PID ", "The game is already running (speed.exe, PID ", StringComparison.Ordinal)
                .Replace("). Закрой её перед изменением модов.", "). Close it before changing mods.", StringComparison.Ordinal)
                .Replace("Не удалось проверить запущенный speed.exe (PID ", "Could not verify the running speed.exe (PID ", StringComparison.Ordinal)
                .Replace("); закрой игру и повтори операцию. ", "); close the game and try again. ", StringComparison.Ordinal);

        return message
            .Replace("Multiple different files target the same path: ",
                "Выберите папку одного варианта мода. В пакете несколько версий файла ", StringComparison.Ordinal)
            .Replace("Managed file changed outside the manager: ",
                "Файл установленного мода изменён вручную. Сохраните свою копию и проверьте файл ", StringComparison.Ordinal)
            .Replace("The mod contents changed after review. Check the mod again.",
                "Содержимое мода изменилось. Проверьте его ещё раз на главной.", StringComparison.Ordinal)
            .Replace("The installed version changed after review. Check the mod again.",
                "За время проверки установленная версия изменилась. Проверьте мод ещё раз на главной.", StringComparison.Ordinal)
            .Replace("The paused mod changed. Restore the original package before continuing.",
                "Папка или архив мода изменились. Для продолжения верните исходный мод на прежнее место.", StringComparison.Ordinal)
            .Replace("This paused installation predates package verification. Roll it back before reinstalling.",
                "Это установка из старой версии. Откатите её во вкладке «Восстановление» и установите мод заново.", StringComparison.Ordinal)
            .Replace("Another version of this mod is already installed.",
                "Сначала удалите установленную версию этого мода.", StringComparison.Ordinal)
            .Replace("Restoring this mod would leave all its files overridden by other installed mods.",
                "Другие установленные моды заменяют все файлы этой версии. Сначала отключите их.", StringComparison.Ordinal)
            .Replace("changed during install, left untouched: ",
                "Файл изменился во время установки. Менеджер сохранил вашу версию: ", StringComparison.Ordinal)
            .Replace("Remove the dependent mod first: ", "Сначала удалите зависящий мод: ", StringComparison.Ordinal)
            .Replace("The original file changed since this mod was installed: ", "Исходный файл изменился после установки: ", StringComparison.Ordinal)
            .Replace("The saved mod needs an earlier version of the file: ", "Для включения нужна предыдущая версия файла: ", StringComparison.Ordinal)
            .Replace("Replace with backup: ", "Заменить с резервной копией: ", StringComparison.Ordinal)
            .Replace("Register the car from the package configuration in Ed The Car Dealer before applying the VLT installation.",
                "Зарегистрируйте машину по конфигу пакета в Ed The Car Dealer перед применением VLT.", StringComparison.Ordinal)
            .Replace("VltEd is required by this package but was not found. The game was not changed.",
                "Для этого мода нужна программа VltEd. Файлы игры не изменены.", StringComparison.Ordinal)
            .Replace("Binary is required by this package but was not found. The game was not changed.",
                "Для этого мода нужна программа Binary. Файлы игры не изменены.", StringComparison.Ordinal)
            .Replace("This Binary script requires SpeedReflect.asi, but the helper was not found. The game was not changed.",
                "Этот сценарий Binary требует SpeedReflect.asi, но файл не найден. Файлы игры не изменены.", StringComparison.Ordinal)
            .Replace("Could not verify that the game is closed: ",
                "Не удалось проверить, закрыта ли игра: ", StringComparison.Ordinal)
            .Replace("Could not verify required installation tools: ",
                "Не удалось проверить наличие нужных инструментов: ", StringComparison.Ordinal)
            .Replace("Could not verify transaction safety: ",
                "Не удалось проверить безопасность предыдущих операций: ", StringComparison.Ordinal)
            .Replace("Could not verify unfinished transactions: ",
                "Не удалось проверить незавершённые операции: ", StringComparison.Ordinal)
            .Replace("An active installation of this mod already exists. Roll it back from Installed Mods before installing it again. Existing transaction: ",
                "Этот мод уже установлен. Сначала удалите его во вкладке «Моды». Транзакция: ", StringComparison.Ordinal);
    }

    public static string GetFolderPickerInitialPath(string selectedModPath)
    {
        if (string.IsNullOrWhiteSpace(selectedModPath)) return "";
        try
        {
            var fullPath = Path.GetFullPath(selectedModPath);
            var candidate = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath) ?? "";
            return Directory.Exists(candidate) ? candidate : "";
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return "";
        }
    }

    public static bool ShouldKeepPendingContinuation(
        bool isResume,
        bool awaitingProfileSave,
        bool recoveryRequired,
        string transactionState,
        bool succeeded = false) =>
        awaitingProfileSave
        || (isResume
            && !recoveryRequired
            && !succeeded
            && (string.Equals(transactionState, "awaiting-profile-save", StringComparison.OrdinalIgnoreCase)
                || string.Equals(transactionState, "unknown", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(transactionState)));

    public static bool ShouldAutoForgetAfterRemoval(
        bool settingEnabled,
        bool removalSucceeded,
        string command,
        string state) =>
        settingEnabled
        && removalSucceeded
        && (command is "remove" or "rollback"
            || (command == "recover"
                && state.Equals("awaiting-profile-save", StringComparison.OrdinalIgnoreCase)));

    public static ManagedModActionOutcome MergeAutomaticForgetFailure(
        ManagedModActionOutcome removal,
        ManagedModActionOutcome forget,
        string removalHeading,
        string forgetFailureHeading,
        string forgetLogHeading)
    {
        var forgetLog = string.IsNullOrWhiteSpace(forget.OperationLogPath)
            ? ""
            : Environment.NewLine + forgetLogHeading + forget.OperationLogPath;
        return removal with
        {
            Success = false,
            Messages = removal.Messages.Concat(forget.Messages).ToArray(),
            Errors = removal.Errors.Concat(forget.Errors).ToArray(),
            Details = removalHeading + Environment.NewLine + removal.Details
                + Environment.NewLine + Environment.NewLine
                + forgetFailureHeading + Environment.NewLine + forget.Details + forgetLog
        };
    }

    public static IReadOnlyList<ModManagerEntry> Filter(
        IEnumerable<ModManagerEntry> entries,
        ManagedModsView view) => view switch
    {
        ManagedModsView.Managed => entries.Where(entry => !entry.IsHistory && !entry.IsRecovery).ToArray(),
        ManagedModsView.Recovery => entries.Where(entry => entry.IsRecovery).ToArray(),
        ManagedModsView.History => entries.Where(entry => entry.IsHistory && !entry.IsRecovery).ToArray(),
        _ => []
    };
}
