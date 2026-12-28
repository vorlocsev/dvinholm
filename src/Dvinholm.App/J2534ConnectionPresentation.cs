namespace Dvinholm.App;

/// <summary>
/// Separation between payload-free Aurora activity and locally visible adapter
/// metadata. Vendor version strings are untrusted, and must never flow into
/// MainWindow.SetStatus or the home page's last-activity feed.
/// </summary>
internal static class J2534ConnectionPresentation
{
    internal const string DisconnectedDetails = "J2534 adapter details: disconnected.";

    internal static string DisconnectedDetailsForLanguage(bool english) =>
        english ? DisconnectedDetails : "Сведения об адаптере J2534: нет подключения.";
    internal const string ConnectedActivity =
        "Connected to J2534 CAN. Driver-reported details are in the local adapter workspace.";
    internal const string ReadErrorActivity =
        "J2534 CAN read failed. Check the adapter connection and restart monitoring if needed.";

    internal static string LocalDetails(
        J2534Native.AdapterVersionInfo? version,
        J2534Native.AdapterCapabilities? capabilities,
        bool english = true)
    {
        if (!english)
        {
            // Sanitize vendor-supplied values exactly as in the English report.
            var versionRu = version is null
                ? "версия не предоставлена"
                : "API " + Clean(version.Api, english: false) +
                  " · DLL " + Clean(version.Dll, english: false) +
                  " · FW " + Clean(version.Firmware, english: false);
            var capabilitiesRu = capabilities is null
                ? "возможности не предоставлены"
                : "Аппаратные фильтры " + (capabilities.HardwareCanFilters ? "доступны" : "недоступны") +
                  " · запрос версии " + (capabilities.VersionQuery ? "доступен" : "недоступен");
            return "Данные драйвера (не проверены; только локально): " +
                   versionRu + " · " + capabilitiesRu;
        }

        var versionText = version is null
            ? "version not reported"
            : "API " + Clean(version.Api) +
              " · DLL " + Clean(version.Dll) +
              " · FW " + Clean(version.Firmware);

        var capabilityText = capabilities is null
            ? "capabilities not reported"
            : "HW filters " + (capabilities.HardwareCanFilters ? "available" : "unavailable") +
              " · version query " + (capabilities.VersionQuery ? "available" : "unavailable");

        return "Driver-reported (unverified; local workspace only): " +
               versionText + " · " + capabilityText;
    }

    internal enum ConnectionFailureKind { Architecture, Inspection, General }

    // UI-thread state. Editing the settings or starting another attempt
    // invalidates both a displayed failure and any pending completion.
    internal sealed class FailureState
    {
        private long _revision;
        internal ConnectionFailureKind? Current { get; private set; }

        internal long Reset()
        {
            Current = null;
            return ++_revision;
        }

        internal bool TrySet(long revision, ConnectionFailureKind failure)
        {
            if (revision != _revision) return false;
            Current = failure;
            return true;
        }
    }

    // Only the session's return value means success. A rejected connection
    // with an empty diagnostic still needs a safe, generic failure message.
    internal static ConnectionFailureKind? ClassifyConnectionResult(bool connected, string? error)
    {
        if (connected)
            return null;
        if (error?.StartsWith("Unsupported J2534 DLL architecture:", StringComparison.Ordinal) == true)
            return ConnectionFailureKind.Architecture;
        if (error?.StartsWith("Unable to inspect the selected J2534 DLL.", StringComparison.Ordinal) == true)
            return ConnectionFailureKind.Inspection;
        return ConnectionFailureKind.General;
    }

    internal static string LocalConnectionFailure(ConnectionFailureKind kind, bool english) =>
        kind switch
        {
            ConnectionFailureKind.Architecture => english
                ? "Incompatible driver architecture. Select a driver matching the application."
                : "Несовместимая архитектура драйвера. Выберите драйвер соответствующей разрядности.",
            ConnectionFailureKind.Inspection => english
                ? "Cannot inspect the driver file. Check its availability and PE format."
                : "Не удалось проверить файл драйвера. Проверьте его доступность и формат PE.",
            _ => english ? "Connection failed. Check the selected driver and adapter."
                : "Подключение не выполнено. Проверьте выбранный драйвер и адаптер."
        };

    private static string Clean(string? value, bool english = true)
    {
        if (string.IsNullOrWhiteSpace(value))
            return english ? "not supplied" : "не предоставлено";

        // Display only: redaction is not authorization to copy this metadata to
        // public activity or persist it in a report.
        var sanitized = J2534Native.SanitizeDriverDiagnostic(value);
        return string.IsNullOrWhiteSpace(sanitized)
            ? (english ? "not supplied" : "не предоставлено")
            : sanitized.Length > 80 ? sanitized[..80] + "…" : sanitized;
    }
}
