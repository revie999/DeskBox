using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Platform;
using Microsoft.Win32;

namespace DeskBox.Services;

internal sealed class HiddenDesktopFileRecord
{
    public string Path { get; set; } = string.Empty;
    public bool HasOriginalPosition { get; set; }
    public int OriginalX { get; set; }
    public int OriginalY { get; set; }
}

internal sealed class HiddenDesktopFileLedger
{
    public List<HiddenDesktopFileRecord> HiddenFiles { get; set; } = [];
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(
    typeof(HiddenDesktopFileLedger),
    TypeInfoPropertyName = "HiddenDesktopFileLedger")]
internal sealed partial class VirtualDesktopHiddenFileJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Selectively hides ONLY desktop files/folders currently organized inside DeskBox
/// virtual boxes by applying <see cref="FileAttributes.Hidden"/> (tracked in a durable
/// ledger) while leaving Windows Shell icons ("This PC", "Recycle Bin", "Control Panel",
/// "Network") and any unorganized or released files 100% native on the real desktop.
/// Uses zero Explorer DLL injection and zero physical file movement.
/// </summary>
internal static partial class VirtualDesktopHiddenIconService
{
    private const int ShcneUpdateItem = 0x00002000;
    private const int ShcneUpdateDir = 0x00001000;
    private const uint ShcnfPathW = 0x0005;
    private const uint ShcnfFlushNoWait = 0x3000;

    private static readonly object s_syncGate = new();
    private static readonly object s_debounceGate = new();
    private static CancellationTokenSource? s_debounceCts;
    private static HiddenDesktopFileLedger? s_cachedLedger;
    private static volatile HashSet<string> s_managedHiddenSnapshot =
        new(StringComparer.OrdinalIgnoreCase);
    private static bool s_snapshotInitialized;
    private static readonly HashSet<string> s_outboundDragUnhiddenPaths =
        new(StringComparer.OrdinalIgnoreCase);

    [LibraryImport(
        "shell32.dll",
        EntryPoint = "SHChangeNotify",
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial void SHChangeNotify(
        int wEventId,
        uint uFlags,
        string? dwItem1,
        nint dwItem2);

    /// <summary>
    /// Fast O(1) check used by <see cref="FileService"/> so DeskBox continues displaying
    /// desktop items that DeskBox itself marked Hidden for virtual-box organization, while
    /// still respecting real hidden files like desktop.ini or user-hidden files.
    /// </summary>
    internal static bool IsManagedHiddenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (!s_snapshotInitialized)
        {
            lock (s_syncGate)
            {
                if (!s_snapshotInitialized)
                {
                    _ = LoadLedgerLocked();
                    s_snapshotInitialized = true;
                }
            }
        }

        HashSet<string> snapshot = s_managedHiddenSnapshot;
        if (snapshot.Count == 0)
        {
            return false;
        }

        string? normalized = TryNormalizePath(path);
        return !string.IsNullOrEmpty(normalized) && snapshot.Contains(normalized);
    }

    internal static bool IsExplorerShowingHiddenFiles()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                writable: false);
            return key?.GetValue("Hidden") is int val && val == 1;
        }
        catch
        {
            return false;
        }
    }

    internal static bool HasPersistedHiddenFiles()
    {
        lock (s_syncGate)
        {
            return LoadLedgerLocked().HiddenFiles.Count > 0;
        }
    }

    /// <summary>
    /// Temporarily removes <see cref="FileAttributes.Hidden"/> from managed desktop items
    /// while an outbound drag is in flight so dropping them into another folder (e.g. D:\Work)
    /// or external app never leaves the destination file carrying a Hidden attribute.
    /// Keeps them registered in <see cref="s_managedHiddenSnapshot"/> so DeskBox doesn't lose them.
    /// </summary>
    internal static void BeginOutboundDragUnhide(IEnumerable<string> paths)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (s_syncGate)
        {
            HashSet<string> snapshot = s_managedHiddenSnapshot;
            if (snapshot.Count == 0)
            {
                return;
            }

            foreach (string raw in paths)
            {
                string? normalized = TryNormalizePath(raw);
                if (string.IsNullOrEmpty(normalized) || !snapshot.Contains(normalized))
                {
                    continue;
                }

                if (!s_outboundDragUnhiddenPaths.Add(normalized))
                {
                    continue;
                }

                TrySetHiddenAttribute(normalized, hidden: false);
            }
        }
    }

    internal static void EndOutboundDragUnhide(IEnumerable<string> paths)
    {
        lock (s_syncGate)
        {
            foreach (string raw in paths)
            {
                string? normalized = TryNormalizePath(raw);
                if (!string.IsNullOrEmpty(normalized))
                {
                    s_outboundDragUnhiddenPaths.Remove(normalized);
                }
            }
        }
    }

    internal static void ScheduleSyncHiddenDesktopFiles(
        Func<IReadOnlyCollection<string>> desiredPathsProvider,
        int delayMs = 180)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        lock (s_debounceGate)
        {
            try { s_debounceCts?.Cancel(); } catch (ObjectDisposedException) { }
            s_debounceCts = cts;
        }

        _ = Task.Run(() =>
        {
            using (cts)
            {
                try
                {
                    if (delayMs > 0 && token.WaitHandle.WaitOne(delayMs))
                    {
                        return;
                    }

                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    IReadOnlyCollection<string> desired = desiredPathsProvider();
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    SyncHiddenDesktopFiles(desired);
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    App.LogVerbose($"[VirtualDesktopHidden] Debounced sync skipped: {ex.Message}");
                }
            }
        });
    }

    internal static void CancelPendingSync()
    {
        lock (s_debounceGate)
        {
            try { s_debounceCts?.Cancel(); } catch (ObjectDisposedException) { }
            s_debounceCts = null;
        }
    }

    internal static void RestoreAllHiddenDesktopFiles()
    {
        CancelPendingSync();
        SyncHiddenDesktopFiles([]);
    }

    internal static void SyncHiddenDesktopFiles(
        IReadOnlyCollection<string> desiredHiddenPaths,
        IReadOnlyDictionary<string, DesktopIconPoint>? explicitRestorePositions = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var normalizedDesired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (desiredHiddenPaths is not null)
        {
            foreach (string raw in desiredHiddenPaths)
            {
                string? normalized = TryNormalizePath(raw);
                if (!string.IsNullOrEmpty(normalized))
                {
                    normalizedDesired.Add(normalized);
                }
            }
        }

        Dictionary<string, DesktopIconPoint>? restorePositionsToApply = null;
        var affectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (s_syncGate)
        {
            HiddenDesktopFileLedger ledger = LoadLedgerLocked();
            if (normalizedDesired.Count == 0 && ledger.HiddenFiles.Count == 0)
            {
                return;
            }

            var ledgerByPath = new Dictionary<string, HiddenDesktopFileRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (HiddenDesktopFileRecord rec in ledger.HiddenFiles)
            {
                string? norm = TryNormalizePath(rec.Path);
                if (!string.IsNullOrEmpty(norm))
                {
                    rec.Path = norm;
                    ledgerByPath[norm] = rec;
                }
            }

            bool ledgerChanged = false;

            // 1. Unhide any path that is no longer inside any active virtual box (released,
            //    dragged out to desktop, box closed, dissolved, or app exit).
            foreach (string trackedPath in ledgerByPath.Keys.ToArray())
            {
                if (normalizedDesired.Contains(trackedPath))
                {
                    continue;
                }

                HiddenDesktopFileRecord record = ledgerByPath[trackedPath];
                ledgerByPath.Remove(trackedPath);
                ledgerChanged = true;

                if (!File.Exists(trackedPath) && !Directory.Exists(trackedPath))
                {
                    continue;
                }

                if (TrySetHiddenAttribute(trackedPath, hidden: false))
                {
                    NotifyItemUpdated(trackedPath, affectedDirectories);
                }

                if (explicitRestorePositions is not null &&
                    explicitRestorePositions.TryGetValue(trackedPath, out DesktopIconPoint dropPt))
                {
                    restorePositionsToApply ??= new Dictionary<string, DesktopIconPoint>(StringComparer.OrdinalIgnoreCase);
                    restorePositionsToApply[trackedPath] = dropPt;
                }
                else if (record.HasOriginalPosition)
                {
                    restorePositionsToApply ??= new Dictionary<string, DesktopIconPoint>(StringComparer.OrdinalIgnoreCase);
                    restorePositionsToApply[trackedPath] = new DesktopIconPoint(record.OriginalX, record.OriginalY);
                }
            }

            // 2. Identify brand-new paths to hide and capture their current desktop coordinates
            //    before hiding so releasing or dissolving restores their original slots.
            var newCandidates = new List<string>();
            var existingToEnsureHidden = new List<string>();
            foreach (string desiredPath in normalizedDesired)
            {
                if (s_outboundDragUnhiddenPaths.Contains(desiredPath))
                {
                    continue;
                }

                if (!File.Exists(desiredPath) && !Directory.Exists(desiredPath))
                {
                    if (ledgerByPath.Remove(desiredPath))
                    {
                        ledgerChanged = true;
                    }
                    continue;
                }

                if (ledgerByPath.ContainsKey(desiredPath))
                {
                    existingToEnsureHidden.Add(desiredPath);
                    continue;
                }

                // Safety invariant: never claim files that were ALREADY hidden before DeskBox
                // touched them (e.g. desktop.ini or user's own hidden files).
                if (TryGetAttributes(desiredPath, out FileAttributes attrs) &&
                    (attrs & FileAttributes.Hidden) != 0)
                {
                    continue;
                }

                newCandidates.Add(desiredPath);
            }

            IReadOnlyDictionary<string, DesktopIconPoint>? capturedPositions = null;
            if (newCandidates.Count > 0)
            {
                try
                {
                    capturedPositions = DesktopIconPositionInterop.TryCaptureDesktopPositions(newCandidates);
                }
                catch
                {
                }
            }

            foreach (string path in newCandidates)
            {
                if (!TrySetHiddenAttribute(path, hidden: true))
                {
                    // Public Desktop items fail with UnauthorizedAccessException when non-elevated;
                    // skip silently without polluting the ledger.
                    continue;
                }

                DesktopIconPoint pt = default;
                bool hasPos = capturedPositions is not null &&
                              capturedPositions.TryGetValue(path, out pt);
                ledgerByPath[path] = new HiddenDesktopFileRecord
                {
                    Path = path,
                    HasOriginalPosition = hasPos,
                    OriginalX = hasPos ? pt.X : 0,
                    OriginalY = hasPos ? pt.Y : 0
                };
                ledgerChanged = true;
                NotifyItemUpdated(path, affectedDirectories);
            }

            foreach (string path in existingToEnsureHidden)
            {
                if (TryGetAttributes(path, out FileAttributes attrs) &&
                    (attrs & FileAttributes.Hidden) == 0 &&
                    TrySetHiddenAttribute(path, hidden: true))
                {
                    NotifyItemUpdated(path, affectedDirectories);
                }
            }

            // Prune entries whose files were deleted or moved off Desktop externally.
            foreach (string trackedPath in ledgerByPath.Keys.ToArray())
            {
                if (!File.Exists(trackedPath) && !Directory.Exists(trackedPath))
                {
                    ledgerByPath.Remove(trackedPath);
                    ledgerChanged = true;
                }
            }

            if (ledgerChanged)
            {
                ledger.HiddenFiles = ledgerByPath.Values
                    .OrderBy(static e => e.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                SaveLedgerLocked(ledger);
            }
        }

        if (affectedDirectories.Count > 0)
        {
            foreach (string dir in affectedDirectories)
            {
                try
                {
                    SHChangeNotify(ShcneUpdateDir, ShcnfPathW | ShcnfFlushNoWait, dir, 0);
                }
                catch
                {
                }
            }

            DesktopIconPositionInterop.NotifyDesktopNamespaceUpdated();
        }

        if (restorePositionsToApply is { Count: > 0 })
        {
            try
            {
                _ = DesktopIconPositionInterop.TryRestoreDesktopPositions(restorePositionsToApply);
            }
            catch
            {
            }
        }
    }

    internal static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        attributes = default;
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TrySetHiddenAttribute(string path, bool hidden)
    {
        try
        {
            FileAttributes current = File.GetAttributes(path);
            FileAttributes updated = hidden
                ? current | FileAttributes.Hidden
                : current & ~FileAttributes.Hidden;
            if (updated == current)
            {
                return true;
            }

            File.SetAttributes(path, updated);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[VirtualDesktopHidden] SetAttributes({hidden}) failed for '{path}': {ex.Message}");
            return false;
        }
    }

    private static void NotifyItemUpdated(string path, HashSet<string> affectedDirectories)
    {
        try
        {
            SHChangeNotify(ShcneUpdateItem, ShcnfPathW | ShcnfFlushNoWait, path, 0);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                affectedDirectories.Add(dir);
            }
        }
        catch
        {
        }
    }

    private static string GetLedgerPath() =>
        Path.Combine(DeskBoxDataPathService.Current.DataDirectory, "virtual-desktop-hidden-files.json");

    private static HiddenDesktopFileLedger LoadLedgerLocked()
    {
        if (s_cachedLedger is not null)
        {
            return s_cachedLedger;
        }

        HiddenDesktopFileLedger loaded = new();
        try
        {
            string path = GetLedgerPath();
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                loaded = JsonSerializer.Deserialize(
                    json,
                    VirtualDesktopHiddenFileJsonContext.Default.HiddenDesktopFileLedger)
                    ?? new HiddenDesktopFileLedger();
            }
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[VirtualDesktopHidden] Failed to load ledger: {ex.Message}");
        }

        s_cachedLedger = loaded;
        RebuildSnapshotLocked(loaded);
        s_snapshotInitialized = true;
        return loaded;
    }

    private static void SaveLedgerLocked(HiddenDesktopFileLedger ledger)
    {
        s_cachedLedger = ledger;
        RebuildSnapshotLocked(ledger);
        s_snapshotInitialized = true;

        try
        {
            string path = GetLedgerPath();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (ledger.HiddenFiles.Count == 0)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                return;
            }

            string json = JsonSerializer.Serialize(
                ledger,
                VirtualDesktopHiddenFileJsonContext.Default.HiddenDesktopFileLedger);
            File.WriteAllText(path, json);
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[VirtualDesktopHidden] Failed to save ledger: {ex.Message}");
        }
    }

    private static void RebuildSnapshotLocked(HiddenDesktopFileLedger ledger)
    {
        var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (HiddenDesktopFileRecord rec in ledger.HiddenFiles)
        {
            string? norm = TryNormalizePath(rec.Path);
            if (!string.IsNullOrEmpty(norm))
            {
                next.Add(norm);
            }
        }

        s_managedHiddenSnapshot = next;
    }

    private static string? TryNormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch
        {
            return null;
        }
    }
}
