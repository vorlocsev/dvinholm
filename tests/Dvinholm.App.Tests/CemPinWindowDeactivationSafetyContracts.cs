namespace Dvinholm.App.Tests;

/// <summary>
/// Static WinUI event wiring contracts plus disposal semantics already covered
/// by CemPinSecretTests. Does not load an actual WinUI Window or expose a PIN.
/// </summary>
public sealed class CemPinWindowDeactivationSafetyContracts
{
    private static string Source(string relative)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory);
             directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName,
                relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException(relative);
    }

    [Fact]
    public void WinUiDeactivationEventIsWiredOnlyForDevelopment()
    {
        var main = Source("src/Dvinholm.App/MainWindow.xaml.cs");
        var start = main.IndexOf(
            "Activated += (_, args) => OnCemPinWindowActivationChanged(", StringComparison.Ordinal);
        Assert.True(start > 0);
        var region = main[start..Math.Min(main.Length, start + 210)];
        Assert.Contains("WindowActivationState == WindowActivationState.Deactivated", region);
        Assert.Contains("#if DVINHOLM_DEVELOPMENT_FEATURES", main[
            Math.Max(0, start - 360)..start]);
        Assert.DoesNotContain("PassThru", region);
        Assert.DoesNotContain("Send(", region);
    }

    [Fact]
    public void DeactivationClearsRevealedMaterialButNotUnopenedHiddenResult()
    {
        var pin = Source("src/Dvinholm.App/MainWindow.CemPin.cs");
        var start = pin.IndexOf("private void OnCemPinWindowActivationChanged(",
            StringComparison.Ordinal);
        var end = pin.IndexOf("private void ClearCemPinMaterial()", start,
            StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var method = pin[start..end];
        Assert.Contains("if (!windowDeactivated || _cemPinShownAt == 0)", method);
        Assert.Contains("ClearCemPinMaterial();", method);
        Assert.DoesNotContain("CemPinResultText.Text =", method);
        Assert.DoesNotContain("PassThru", method);
        Assert.DoesNotContain("OpenCemPinStore", method);
        Assert.DoesNotContain("ReadCemPin_Click", method);
    }

    [Fact]
    public void ClearWipesSensitiveResultAndDoesNotLeaveRevealEnabled()
    {
        var pin = Source("src/Dvinholm.App/MainWindow.CemPin.cs");
        var start = pin.IndexOf("private void ClearCemPinMaterial()", StringComparison.Ordinal);
        var end = pin.IndexOf("private bool TryGetCemPinRange(", start, StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var method = pin[start..end];
        foreach (var required in new[] {
            "_cemPinViewTimer = null;", "_cemPinShownAt = 0;",
            "_cemPinResult?.Dispose();", "_cemPinResult = null;",
            "_cemPinResultGuard?.Dispose();", "_cemPinLoadedFromStore = false;",
            "CemPinResultText.Text = CemText(", "CemPinRevealButton.IsEnabled = false;"
        }) Assert.Contains(required, method);
        var stop = method.IndexOf("timer.Stop();", StringComparison.Ordinal);
        Assert.True(stop > method.IndexOf("_cemPinResult?.Dispose();", StringComparison.Ordinal));
        Assert.True(stop > method.IndexOf("CemPinResultText.Text =", StringComparison.Ordinal));
        Assert.Contains("timer.Tick -= CemPinViewTimer_Tick;", method);
        Assert.DoesNotContain("Convert.ToHexString(", method);
    }

    [Fact]
    public void LeavingCemWorkspaceAlreadyClearsDiagnosticAndPinResult()
    {
        var main = Source("src/Dvinholm.App/MainWindow.xaml.cs");
        var begin = main.IndexOf("private void DashboardNavigate(", StringComparison.Ordinal);
        var end = main.IndexOf("private void WorkspaceNavigate_Click(", begin,
            StringComparison.Ordinal);
        Assert.True(begin > 0 && end > begin);
        Assert.Contains("_udsCts?.Cancel();", main[begin..end]);
        Assert.Contains("ClearDiagnosticReadResult();", main[begin..end]);
        var clearing = main.IndexOf("private long ClearDiagnosticReadResult(",
            StringComparison.Ordinal);
        var next = main.IndexOf("private void ClearDiagnosticResult_Click(", clearing,
            StringComparison.Ordinal);
        Assert.True(clearing > 0 && next > clearing);
        Assert.Contains("ClearCemPinMaterial();", main[clearing..next]);
    }

    [Fact]
    public void EncryptedPinSaveDoesNotBlockWinUiDispatcherAndRechecksLease()
    {
        var pin = Source("src/Dvinholm.App/MainWindow.CemPin.cs");
        var start = pin.IndexOf("private async void ReadCemPin_Click(", StringComparison.Ordinal);
        var end = pin.IndexOf("#else", start, StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var method = pin[start..end];
        var offloadedSave = method.IndexOf("await Task.Run(() => store.Save(candidate, partNumber, cts.Token));",
            StringComparison.Ordinal);
        var lateLease = method.IndexOf("cts.IsCancellationRequested || guard.IsCurrent != true || !result.HasPin",
            StringComparison.Ordinal);
        var rollback = method.IndexOf("await Task.Run(() => store.Delete(savedEntry));",
            StringComparison.Ordinal);
        var publish = method.IndexOf("_cemPinResult = result;", StringComparison.Ordinal);
        var cleanup = method.IndexOf("_udsGate.Release();", StringComparison.Ordinal);
        Assert.True(offloadedSave > 0);
        Assert.True(lateLease > offloadedSave);
        Assert.True(rollback > lateLease);
        Assert.True(publish > rollback);
        Assert.True(cleanup > publish);
        Assert.Contains("savedEntry = await Task.Run(() => store.Save(candidate, partNumber, cts.Token));", method);
        Assert.Contains("if (savedEntry is not null && store is not null)", method);
        Assert.Contains("_udsResultLifetime.CanDisplay(generation)", method[offloadedSave..publish]);
        Assert.DoesNotContain("OpenCemPinStore().Save(result, identity.PartNumber)", method);
    }

    [Fact]
    public void SavedPinDeletionRequiresSeparateConfirmationAndCurrentGeneration()
    {
        var saved = Source("src/Dvinholm.App/MainWindow.CemPinSaved.cs");
        var branch = saved.IndexOf("if (action == ContentDialogResult.Secondary)",
            StringComparison.Ordinal);
        var confirm = saved.IndexOf("await confirm.ShowAsync()", branch, StringComparison.Ordinal);
        var accepted = saved.IndexOf("!= ContentDialogResult.Primary", confirm, StringComparison.Ordinal);
        var generation = saved.IndexOf("!SelectionCurrent()", accepted,
            StringComparison.Ordinal);
        var unavailableDelete = saved.IndexOf(
            "await Task.Run(() => store.DeleteUnavailable(unavailable, SelectionCurrent));",
            generation, StringComparison.Ordinal);
        var delete = saved.IndexOf("await Task.Run(() => store.Delete(saved, SelectionCurrent));",
            unavailableDelete, StringComparison.Ordinal);
        Assert.True(branch > 0 && confirm > branch && accepted > confirm);
        Assert.True(generation > accepted && unavailableDelete > generation);
        Assert.True(delete > unavailableDelete);
        Assert.Contains("Delete permanently", saved);
        Assert.Contains("Удалить окончательно", saved);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", saved);
        // The deletion confirmation must never load or reveal PIN material.
        var confirmation = saved[branch..delete];
        Assert.DoesNotContain("store.Load(", confirmation);
        Assert.DoesNotContain("TryReveal(", confirmation);
        Assert.DoesNotContain("Convert.ToHexString(", confirmation);
    }

    [Fact]
    public void UnavailableRecordsPermitConfirmedDeletionButNeverLoad()
    {
        var saved = Source("src/Dvinholm.App/MainWindow.CemPinSaved.cs");
        Assert.Contains("foreach (var record in inventory.UnavailableRecords)", saved);
        Assert.Contains("Tag = record", saved);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = tag is CemPinSavedEntry;", saved);
        Assert.Contains("dialog.IsSecondaryButtonEnabled = tag is CemPinSavedEntry or CemPinRecordSnapshot;", saved);
        Assert.Contains("selectedTag is CemPinRecordSnapshot", saved);
        Assert.Contains("другому пользователю Windows", saved);
        Assert.Contains("another Windows user", saved);
        Assert.Contains("if (selectedTag is CemPinRecordSnapshot unavailable)", saved);
        Assert.Contains("else if (selectedTag is CemPinSavedEntry saved)", saved);
        Assert.DoesNotContain("store.Load(unavailable", saved);
        Assert.Contains("store.DeleteUnavailable(unavailable, SelectionCurrent)", saved);
        Assert.Contains("selectedTag is CemPinSavedEntry selected", saved);
        Assert.DoesNotContain("store.Load(selected.Id)", saved);
        Assert.DoesNotContain("TryReveal(", saved);
        Assert.DoesNotContain("Convert.ToHexString(", saved);
    }

    [Fact]
    public void SavedPinLoadAndDeleteAreOffDispatcherAndRevalidateGeneration()
    {
        var saved = Source("src/Dvinholm.App/MainWindow.CemPinSaved.cs");
        Assert.Contains("bool SelectionCurrent() => !Volatile.Read(ref _closing) && _udsResultLifetime.CanDisplay(generation);", saved);
        Assert.Contains("var inventory = await Task.Run(store.List);", saved);
        var deletion = saved.IndexOf("await Task.Run(() => store.Delete(saved, SelectionCurrent));",
            StringComparison.Ordinal);
        var deleteCheck = saved.IndexOf(
            "if (!SelectionCurrent()) return;",
            deletion, StringComparison.Ordinal);
        var loaded = saved.IndexOf("loaded = await Task.Run(() => store.Load(selected));",
            StringComparison.Ordinal);
        var loadCheck = saved.IndexOf(
            "if (!SelectionCurrent()) return;",
            loaded, StringComparison.Ordinal);
        var publish = saved.IndexOf("_cemPinResult = CemPinAttemptResult.Restored(loaded);",
            StringComparison.Ordinal);
        Assert.True(deletion > 0 && deleteCheck > deletion);
        Assert.True(loaded > deleteCheck && loadCheck > loaded && publish > loadCheck);
        Assert.Contains("loaded?.Dispose();", saved);
        Assert.Contains("_udsGate.Release();", saved);
        Assert.DoesNotContain(".Delete(saved.Id", saved);
        Assert.DoesNotContain("store.Load(selected.Id", saved);
    }

    [Fact]
    public void OnlyARunningRepeatedTimerCanEnableReveal()
    {
        var pin = Source("src/Dvinholm.App/MainWindow.CemPin.cs");
        var start = pin.IndexOf("private bool TryEnableCemPinReveal()", StringComparison.Ordinal);
        var end = pin.IndexOf("#endif", start, StringComparison.Ordinal);
        var arm = pin[start..end];
        var run = arm.IndexOf("timer.Start();", StringComparison.Ordinal);
        var check = arm.IndexOf("if (CanKeepCemPinResult())", StringComparison.Ordinal);
        var enable = arm.IndexOf("CemPinRevealButton.IsEnabled = true;", StringComparison.Ordinal);
        Assert.Contains("timer.IsRepeating = true;", arm);
        Assert.Contains("timer.Tick += CemPinViewTimer_Tick;", arm);
        Assert.Contains("_cemPinViewTimer is { IsRunning: true, IsRepeating: true }", pin);
        Assert.True(run > 0 && check > run && enable > check);
        Assert.Contains("ClearCemPinMaterial();", arm[enable..]);
    }

    [Theory]
    [InlineData("MainWindow.CemPin.cs", "_cemPinResultGuard = guard;")]
    [InlineData("MainWindow.CemPinSaved.cs", "_cemPinLoadedFromStore = true;")]
    public void LiveAndStoredResultsWithholdSuccessWhenTimerSetupFails(string file, string owner)
    {
        var source = Source("src/Dvinholm.App/" + file);
        var publish = source.IndexOf(owner, StringComparison.Ordinal);
        Assert.True(publish > 0);
        var arm = source.IndexOf("if (!TryEnableCemPinReveal())", publish, StringComparison.Ordinal);
        var hidden = source.IndexOf("CemPinResultText.Text = CemText(", publish, StringComparison.Ordinal);
        Assert.True(arm > publish && hidden > arm);
        Assert.Contains("return;", source[arm..hidden]);
        Assert.DoesNotContain("CemPinRevealButton.IsEnabled = true;", source[publish..]);
    }

    [Fact]
    public void RevealPublishesToActiveWindowOnlyAfterFinalValidationAndWipesBuffer()
    {
        var pin = Source("src/Dvinholm.App/MainWindow.CemPin.cs");
        var start = pin.IndexOf("private void RevealCemPin_Click(", StringComparison.Ordinal);
        var method = pin[start..pin.IndexOf("#endif", start, StringComparison.Ordinal)];
        var format = method.IndexOf("result.TryReveal(", StringComparison.Ordinal);
        var check = method.IndexOf("if (!accepted", StringComparison.Ordinal);
        var publish = method.IndexOf("CemPinResultText.Text =", StringComparison.Ordinal);
        Assert.True(format > 0 && check > format && publish > check);
        Assert.Contains("if (!_cemPinWindowActive) return;", method[..format]);
        Assert.Contains("!_cemPinWindowActive", method[check..publish]);
        Assert.Contains("!CanKeepCemPinResult()", method[check..publish]);
        Assert.Contains("finally { CryptographicOperations.ZeroMemory(", method[publish..]);
        Assert.DoesNotContain("Convert.ToHexString(", method);
    }

    [Fact]
    public void RevealRemainsExplicitAndLimitedToFifteenSeconds()
    {
        var pin = Source("src/Dvinholm.App/MainWindow.CemPin.cs");
        Assert.Contains("private void RevealCemPin_Click(", pin);
        Assert.Contains("_cemPinShownAt = Stopwatch.GetTimestamp();", pin);
        Assert.Contains("TimeSpan.FromSeconds(15)", pin);
        Assert.Contains("ClearCemPinMaterial();", pin);
        Assert.DoesNotContain("Clipboard.SetContent", pin);
        Assert.DoesNotContain("ApplicationData.Current", pin);
    }
}
