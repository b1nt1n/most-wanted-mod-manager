namespace NfsMwModTool.NewGui;

internal sealed partial class MainForm
{
    internal enum InstallWizardStep { Review, Parameters, Progress, Result }

    internal enum WizardMove { OpenReview, EditParameters, BackToReview, OpenPausedResult, StartInstall, ResumeInstall, ShowResult }

    private ReadOnlyAnalysisResult? _wizardAnalysis;
    private readonly Dictionary<string, PendingDependency> _pendingDependencies;
    private string _wizardReturnModPath = "";
    private bool _wizardConfirmationOpen;
    private bool _quickInstall;
    private bool ShowingQuickInstall => _currentPage == "install" && _quickInstall;

    internal static bool UseQuickInstall(ReadOnlyAnalysisResult? analysis) =>
        analysis is { Blocked: false, PlannedFileCount: > 0, PlannedDatabaseFileCount: 0,
            BinaryScriptCount: 0, VltScriptCount: 0, QuestionCount: 0, Questions.Count: 0,
            RequiresExplicitUpgrade: false, RequiresEdRegistration: false, ReplaceConflictingFiles: false, LoaderChoiceAvailable: false,
            Conflicts.Count: 0, Replacements.Count: 0, WarningCount: 0, Warnings.Count: 0, HasHudConflict: false };

    internal static InstallWizardStep? NextWizardStep(
        InstallWizardStep current, WizardMove move, bool hasParameters, bool allowed = true)
    {
        if (!allowed) return null;

        return (current, move) switch
        {
            (not InstallWizardStep.Progress, WizardMove.OpenReview) => InstallWizardStep.Review,
            (InstallWizardStep.Review, WizardMove.EditParameters) when hasParameters => InstallWizardStep.Parameters,
            (InstallWizardStep.Parameters, WizardMove.BackToReview) => InstallWizardStep.Review,
            (not InstallWizardStep.Progress, WizardMove.OpenPausedResult) => InstallWizardStep.Result,
            (InstallWizardStep.Review, WizardMove.StartInstall) when !hasParameters => InstallWizardStep.Progress,
            (InstallWizardStep.Parameters, WizardMove.StartInstall) when hasParameters => InstallWizardStep.Progress,
            (InstallWizardStep.Result, WizardMove.ResumeInstall) => InstallWizardStep.Progress,
            (InstallWizardStep.Progress, WizardMove.ShowResult) => InstallWizardStep.Result,
            _ => null
        };
    }

    private bool MoveWizard(WizardMove move, bool allowed = true)
    {
        if (NextWizardStep(_installWizardStep, move, _wizardHasParameters, allowed) is not { } step)
            return false;
        _installWizardStep = step;
        return true;
    }

    private bool ConfirmWizardOperation(Func<bool> confirm)
    {
        if (_wizardConfirmationOpen) return false;
        _wizardConfirmationOpen = true;
        try { return confirm(); }
        finally { _wizardConfirmationOpen = false; }
    }

    private void QueueWizardConfirmation(bool resume)
    {
        var animate = _pointerAction;
        BeginInvoke(() => _ = resume ? ConfirmAndResumeAsync(animate) : ConfirmAndRunInstallAsync(animate));
    }

    private bool PreparePausedWizard()
    {
        if (_installOperationRunning || _managerOperationRunning || !HasPendingForGame(_gamePath)
            || !MoveWizard(WizardMove.OpenPausedResult)) return false;

        _wizardGamePath = _pendingGamePath;
        _quickInstall = false;
        _wizardModPath = _pendingModPath;
        _wizardReturnModPath = _pendingDependencies.TryGetValue(NormalizeGamePath(_pendingGamePath), out var dependency)
            && string.Equals(dependency.TransactionPath, NormalizeGamePath(_pendingTransactionPath), StringComparison.OrdinalIgnoreCase)
            ? dependency.OriginalModPath : "";
        _wizardAnalysis = null;
        _wizardIsUpgrade = false;
        _wizardHasParameters = false;
        return true;
    }
}
