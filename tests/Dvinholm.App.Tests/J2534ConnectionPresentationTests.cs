namespace Dvinholm.App.Tests;

/// <summary>
/// Offline contracts separating J2534 vendor metadata and read errors
/// from Aurora home activity. No DLL, device, CAN frame or ECU is accessed.
/// </summary>
public sealed class J2534ConnectionPresentationTests
{
    private const string PrivateVin = "YV1ABCDEF12345678";
    private const string PrivatePath = @"C:\Users\DriverUser\Documents\adapter.dll";

    [Fact]
    public void ConnectedActivityIsConstantAndDoesNotIncludeVendorMetadata()
    {
        var text = J2534ConnectionPresentation.ConnectedActivity;
        Assert.Contains("Connected to J2534 CAN", text);
        Assert.Contains("local adapter workspace", text);
        Assert.DoesNotContain(PrivateVin, text);
        Assert.DoesNotContain("API 04.04", text);
        Assert.DoesNotContain(PrivatePath, text);
    }

    [Fact]
    public void ReadWorkerErrorActivityNeverNeedsVendorExceptionText()
    {
        var text = J2534ConnectionPresentation.ReadErrorActivity;
        Assert.Contains("CAN read failed", text);
        Assert.Contains("Check the adapter", text);
        Assert.DoesNotContain(PrivatePath, text);
        Assert.DoesNotContain(PrivateVin, text);
        Assert.DoesNotContain("Exception", text);
    }

    [Fact]
    public void LocalAdapterDetailsPreserveOrdinaryThreePartVersion()
    {
        var version = new J2534Native.AdapterVersionInfo("FW3.5", "DLL2.6", "API04.04");
        var details = J2534ConnectionPresentation.LocalDetails(version, null);
        Assert.Contains("Driver-reported (unverified; local workspace only)", details);
        Assert.Contains("API API04.04", details);
        Assert.Contains("DLL DLL2.6", details);
        Assert.Contains("FW FW3.5", details);
        Assert.Contains("capabilities not reported", details);
    }

    [Fact]
    public void MissingVersionAndCapabilityDataNeverPretendToBeVerified()
    {
        var details = J2534ConnectionPresentation.LocalDetails(null, null);
        Assert.Contains("version not reported", details);
        Assert.Contains("capabilities not reported", details);
        Assert.DoesNotContain("API 04.04", details);
    }

    [Fact]
    public void HardwareFilterAndVersionQueryCapabilitiesRemainVisibleLocally()
    {
        var version = new J2534Native.AdapterVersionInfo("fw", "dll", "api");
        var supported = new J2534Native.AdapterCapabilities(true, true, false);
        var unsupported = new J2534Native.AdapterCapabilities(false, false, true);
        var yes = J2534ConnectionPresentation.LocalDetails(version, supported);
        var no = J2534ConnectionPresentation.LocalDetails(version, unsupported);
        Assert.Contains("HW filters available", yes);
        Assert.Contains("version query available", yes);
        Assert.Contains("HW filters unavailable", no);
        Assert.Contains("version query unavailable", no);
    }

    [Fact]
    public void UntrustedLocalVersionTextIsRedactedAndBounded()
    {
        var version = new J2534Native.AdapterVersionInfo(
            PrivatePath, "driver\ninfo", new string('Z', 150));
        var details = J2534ConnectionPresentation.LocalDetails(version, null);
        Assert.DoesNotContain(PrivatePath, details);
        Assert.DoesNotContain("driver\ninfo", details);
        Assert.Contains("[local path redacted]", details);
        Assert.DoesNotContain(new string('Z', 150), details);
        Assert.Contains("…", details);
    }

    [Fact]
    public void XamlKeepsMetadataInTheLocalWorkspaceOutsideAuroraHome()
    {
        var xaml = MainXaml();
        Assert.Contains("x:Name=\"AdapterMetadataText\"", xaml);
        Assert.Contains("Text=\"J2534 adapter details: disconnected.\"", xaml);
        Assert.Contains("local diagnostic details", xaml, StringComparison.OrdinalIgnoreCase);
        var home = xaml.IndexOf("<local:AuroraHome", StringComparison.Ordinal);
        var workspace = xaml.IndexOf("<Grid x:Name=\"AuroraWorkspaceHost\"", StringComparison.Ordinal);
        var metadata = xaml.IndexOf("x:Name=\"AdapterMetadataText\"", StringComparison.Ordinal);
        Assert.True(home >= 0 && workspace > home && metadata > workspace);
    }

    [Fact]
    public void RealUiRoutesReadAndConnectionActivityThroughTrustedTextAndResetsMetadata()
    {
        var source = MainWindowSource();
        var readEventStart = source.IndexOf("_session.ReadErrorEpoch += errorEpoch =>", StringComparison.Ordinal);
        Assert.True(readEventStart >= 0, "WinUI must use the originating CAN-bus error epoch.");
        var readEventEnd = source.IndexOf("        };", readEventStart, StringComparison.Ordinal);
        Assert.True(readEventEnd > readEventStart);
        var readEvent = source[readEventStart..readEventEnd];
        var guard = readEvent.IndexOf(
            "if (_closing || _session.ConnectionEpoch != errorEpoch)", StringComparison.Ordinal);
        var clear = readEvent.IndexOf("ClearDiagnosticReadResult();", StringComparison.Ordinal);
        var activity = readEvent.IndexOf(
            "SetStatus(J2534ConnectionPresentation.ReadErrorActivity);", StringComparison.Ordinal);
        Assert.Contains("DispatcherQueue.TryEnqueue(", readEvent);
        Assert.True(guard > 0 && clear > guard && activity > clear,
            "A delayed error cannot clear new-connection results or publish stale Aurora activity.");
        Assert.Contains("if (_connected)", readEvent);
        Assert.DoesNotContain("ex.Message", readEvent);
        Assert.DoesNotContain("SanitizeDriverDiagnostic", readEvent);

        var connectStart = source.IndexOf("private async void Connect_Click(", StringComparison.Ordinal);
        var connectEnd = source.IndexOf("private void Start_Click(", connectStart, StringComparison.Ordinal);
        Assert.True(connectStart >= 0 && connectEnd > connectStart);
        var connect = source[connectStart..connectEnd];
        Assert.Contains("J2534ConnectionPresentation.LocalDetails(", connect);
        Assert.Contains("SetStatus(J2534ConnectionPresentation.ConnectedActivity);", connect);
        Assert.True(connect.Split(
            "J2534ConnectionPresentation.DisconnectedDetailsForLanguage(_unifiedEnglish);").Length >= 3);
        Assert.Contains("_adapterMetadataConnected = false;", connect);
        Assert.Contains("_adapterMetadataConnected = true;", connect);
        Assert.Contains("_session.AdapterVersion, _session.AdapterCapabilities, _unifiedEnglish", connect);
        Assert.DoesNotContain("versionText", connect);
        Assert.DoesNotContain("capabilityText", connect);
        Assert.DoesNotContain("SetStatus(\"Connected · J2534 · CAN · \"", connect);
        Assert.DoesNotContain("_session.AdapterVersionStatus", connect);
        Assert.Contains("ConnectButton.Content = AuroraUiText(\"Отключить\", \"Disconnect\");", connect);
    }

    [Theory]
    [InlineData("Unsupported J2534 DLL architecture:", "Incompatible driver architecture", "Несовместимая архитектура")]
    [InlineData("Unable to inspect the selected J2534 DLL.", "Cannot inspect", "Не удалось проверить")]
    [InlineData("Unknown vendor error", "Connection failed", "Подключение не выполнено")]
    public void LocalConnectionFailureIsBilingualAndNeverEchoesRawDiagnostics(
        string prefix, string expectedEnglish, string expectedRussian)
    {
        var raw = prefix + " " + PrivatePath + " " + PrivateVin;
        var failure = J2534ConnectionPresentation.ClassifyConnectionResult(false, raw);
        Assert.NotNull(failure);
        var en = J2534ConnectionPresentation.LocalConnectionFailure(failure.Value, true);
        var ru = J2534ConnectionPresentation.LocalConnectionFailure(failure.Value, false);
        Assert.Contains(expectedEnglish, en);
        Assert.Contains(expectedRussian, ru);
        foreach (var message in new[] { en, ru })
        {
            Assert.DoesNotContain(PrivatePath, message);
            Assert.DoesNotContain(PrivateVin, message);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("PassThruOpen failed: Unsupported J2534 DLL architecture: x86")]
    [InlineData("PassThruConnect failed: Unable to inspect the selected J2534 DLL.")]
    public void RejectionWithoutAKnownDiagnosticStillHasAGenericFailure(string? diagnostic)
    {
        Assert.Equal(J2534ConnectionPresentation.ConnectionFailureKind.General,
            J2534ConnectionPresentation.ClassifyConnectionResult(false, diagnostic));
    }

    [Fact]
    public void SuccessNeverRetainsADiagnosticForTheNextLanguageSwitch()
    {
        Assert.Null(J2534ConnectionPresentation.ClassifyConnectionResult(true, string.Empty));
        Assert.Null(J2534ConnectionPresentation.ClassifyConnectionResult(true,
            "Unsupported J2534 DLL architecture: " + PrivatePath));
    }

    [Fact]
    public void LateDriverFailureCannotReplaceAnotherAttemptOrReappearAfterEditing()
    {
        var state = new J2534ConnectionPresentation.FailureState();
        var first = state.Reset();
        var second = state.Reset();
        Assert.False(state.TrySet(first, J2534ConnectionPresentation.ConnectionFailureKind.General));
        Assert.Null(state.Current);
        Assert.True(state.TrySet(second, J2534ConnectionPresentation.ConnectionFailureKind.Inspection));
        Assert.False(state.TrySet(first, J2534ConnectionPresentation.ConnectionFailureKind.Architecture));
        Assert.Equal(J2534ConnectionPresentation.ConnectionFailureKind.Inspection, state.Current);

        state.Reset();
        Assert.Null(state.Current);
        Assert.False(state.TrySet(second, J2534ConnectionPresentation.ConnectionFailureKind.Inspection));
        Assert.Null(state.Current);
    }

    [Fact]
    public void InputEditsInvalidateFailuresButLanguageSwitchesOnlyRender()
    {
        var source = MainWindowSource();
        Assert.Contains("CanConnectionMode.SelectionChanged += (_, _) => InvalidateAdapterConnectionFailure();", source);
        foreach (var handler in new[] { "DllPath_TextChanged", "BaudRate_SelectionChanged" })
        {
            var start = source.IndexOf("private void " + handler + "(", StringComparison.Ordinal);
            var end = source.IndexOf("private ", start + 1, StringComparison.Ordinal);
            Assert.Contains("InvalidateAdapterConnectionFailure();", source[start..end]);
        }

        var invalidate = source.IndexOf("private void InvalidateAdapterConnectionFailure()", StringComparison.Ordinal);
        var endInvalidate = source.IndexOf("private ", invalidate + 1, StringComparison.Ordinal);
        Assert.Contains("_adapterConnectionFailure.Reset();", source[invalidate..endInvalidate]);
        Assert.Contains("if (_adapterConnectionFailure.TrySet(settingsRevision, failure))", source);

        var locale = source.IndexOf("private void RefreshLocalAdapterMetadataLanguage(", StringComparison.Ordinal);
        var next = source.IndexOf("private void J2534Device_SelectionChanged(", locale, StringComparison.Ordinal);
        Assert.Contains("LocalConnectionFailure(failure, _unifiedEnglish)", source[locale..next]);
        Assert.DoesNotContain("InvalidateAdapterConnectionFailure(", source[locale..next]);
        Assert.DoesNotContain("_adapterConnectionFailure.Reset(", source[locale..next]);
    }

    private static string MainXaml() => ReadSource("MainWindow.xaml");

    private static string MainWindowSource() => ReadSource("MainWindow.xaml.cs");

    private static string ReadSource(string filename)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory);
             dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Dvinholm.App", filename);
            if (File.Exists(candidate))
                return File.ReadAllText(candidate);
        }

        throw new FileNotFoundException("Missing source: " + filename);
    }
}
