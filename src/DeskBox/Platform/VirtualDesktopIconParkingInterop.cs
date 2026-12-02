using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Services;

namespace DeskBox.Platform;

internal sealed class ParkedDesktopIconEntry
{
    public string Path { get; set; } = string.Empty;
    public int OriginalX { get; set; }
    public int OriginalY { get; set; }
}

internal sealed class ParkedDesktopIconLedger
{
    public bool AutoArrangeWasEnabled { get; set; }
    public bool SnapToGridWasDisabled { get; set; }
    public List<ParkedDesktopIconEntry> ParkedIcons { get; set; } = [];
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(
    typeof(ParkedDesktopIconLedger),
    TypeInfoPropertyName = "ParkedDesktopIconLedger")]
internal sealed partial class VirtualDesktopParkedIconJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Selectively parks individual Windows Desktop file/folder icons off-screen
/// when they are organized inside DeskBox virtual desktop boxes, while leaving
/// native Shell namespace icons ("This PC", "Recycle Bin", "Network", "Control Panel")
/// and any user-released desktop files visible on the native desktop.
/// Uses zero cross-process memory allocation and zero Explorer DLL injection.
/// </summary>
internal static unsafe partial class VirtualDesktopIconParkingInterop
{
    private const uint CoInitApartmentThreaded = 0x2;
    private const uint ClsctxInprocServer = 0x1;
    private const uint ClsctxLocalServer = 0x4;
    private const int SwcDesktop = 8;
    private const int SwfoNeedDispatch = 1;
    private const uint SvgioAllView = 0x00000002;
    private const uint ShgdnForParsing = 0x00008000;
    private const uint SvsiPositionItem = 0x00000080;

    private const uint FwfAutoArrange = 0x00000001;
    private const uint FwfSnapToGrid = 0x00000004;
    private const uint FwfNoIcons = 0x00001000;

    private const uint LvmSetItemPosition = 0x1000 + 15;
    private const uint LvmGetEditControl = 0x1000 + 24;
    private const uint LvmSetExtendedListViewStyle = 0x1000 + 54;
    private const uint LvmGetExtendedListViewStyle = 0x1000 + 55;
    private const uint LvsExSnapToGrid = 0x00080000;
    private const uint SmtoAbortIfHung = 0x0002;

    private const int OffScreenMarginPx = 256;

    private static readonly Guid ClsidShellWindows =
        new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");

    private static readonly Guid IidIShellWindows =
        new("85CB6900-4D95-11CF-960C-0080C7F4EE85");

    private static readonly Guid IidIServiceProvider =
        new("6D5140C1-7436-11CE-8034-00AA006009FA");

    private static readonly Guid SidSTopLevelBrowser =
        new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    private static readonly Guid IidIShellBrowser =
        new("000214E2-0000-0000-C000-000000000046");

    private static readonly Guid IidIFolderView =
        new("CDE725B0-CCC9-4519-917E-325D72FAB4CE");

    private static readonly Guid IidIFolderView2 =
        new("1AF3A467-214F-4298-908E-06B03E0B39F9");

    private static readonly Guid IidIShellFolder =
        new("000214E6-0000-0000-C000-000000000046");

    private static readonly object s_syncGate = new();
    private static readonly object s_debounceGate = new();
    private static CancellationTokenSource? s_debounceCts;
    private static ParkedDesktopIconLedger? s_cachedLedger;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Data1;
        public nint Data2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct StrRetUnion
    {
        [FieldOffset(0)]
        public nint OleStr;

        [FieldOffset(0)]
        public uint Offset;

        [FieldOffset(0)]
        public fixed byte CStr[260];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StrRet
    {
        public uint Type;
        public StrRetUnion Data;
    }

    private readonly record struct MatchedDesktopViewItem(
        int ListViewIndex,
        string Path,
        nint ChildPidl,
        DesktopIconPoint CurrentPoint);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(nint pv);

    [LibraryImport("shlwapi.dll", EntryPoint = "StrRetToBufW")]
    private static partial int StrRetToBufW(
        ref StrRet pstr,
        nint pidl,
        char* pszBuf,
        uint cchBuf);

    [LibraryImport(
        "user32.dll",
        EntryPoint = "FindWindowExW",
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowExW(
        nint hWndParent,
        nint hWndChildAfter,
        string? lpszClass,
        string? lpszWindow);

    [LibraryImport("user32.dll", EntryPoint = "GetClientRect")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(nint hWnd, out NativeRect lpRect);

    internal static void ScheduleSyncParkedIcons(
        Func<IReadOnlyCollection<string>> desiredPathsProvider,
        int delayMs = 220)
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

                    IReadOnlyCollection<string> desiredPaths = desiredPathsProvider();
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    SyncParkedIcons(desiredPaths);
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    App.LogVerbose($"[VirtualDesktopParking] Debounced sync skipped: {ex.Message}");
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

    internal static bool HasPersistedParkedIcons()
    {
        lock (s_syncGate)
        {
            ParkedDesktopIconLedger ledger = LoadLedgerLocked();
            return ledger.ParkedIcons.Count > 0 ||
                   ledger.AutoArrangeWasEnabled ||
                   ledger.SnapToGridWasDisabled;
        }
    }

    internal static void RestoreAllParkedIcons(int timeoutMs = 2500)
    {
        CancelPendingSync();
        SyncParkedIcons([], timeoutMs);
    }

    internal static void SyncParkedIcons(
        IReadOnlyCollection<string> desiredParkedPaths,
        int timeoutMs = 2400)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var normalizedDesired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (desiredParkedPaths is not null)
        {
            foreach (string raw in desiredParkedPaths)
            {
                string? normalized = TryNormalizePath(raw);
                if (!string.IsNullOrEmpty(normalized))
                {
                    normalizedDesired.Add(normalized);
                }
            }
        }

        lock (s_syncGate)
        {
            ParkedDesktopIconLedger ledger = LoadLedgerLocked();
            if (normalizedDesired.Count == 0 &&
                ledger.ParkedIcons.Count == 0 &&
                !ledger.AutoArrangeWasEnabled &&
                !ledger.SnapToGridWasDisabled)
            {
                return;
            }

            RunBoundedSta(
                "DeskBox.VirtualDesktopIconPark",
                timeoutMs,
                () =>
                {
                    SyncOnStaThreadLocked(normalizedDesired, ledger);
                    return true;
                },
                fallback: false);
        }
    }

    internal static bool IsPointOffScreen(
        DesktopIconPoint point,
        int left,
        int top,
        int right,
        int bottom)
    {
        if (right <= left || bottom <= top)
        {
            return false;
        }

        return point.X < left - OffScreenMarginPx ||
               point.X > right + OffScreenMarginPx ||
               point.Y < top - OffScreenMarginPx ||
               point.Y > bottom + OffScreenMarginPx;
    }

    internal static DesktopIconPoint ComputeParkCoordinate(
        int left,
        int top,
        int right,
        int bottom)
    {
        _ = left;
        _ = top;
        int safeRight = right > 0 ? right : 3840;
        int safeBottom = bottom > 0 ? bottom : 2160;
        // Keep coordinates strictly positive and within signed 16-bit range (<= 30000)
        // so both IFolderView::SelectAndPositionItems and LVM_SETITEMPOSITION accept them
        // cleanly without negative-coordinate clamping or overflow.
        int parkX = Math.Clamp(safeRight + 10000, 10000, 30000);
        int parkY = Math.Clamp(safeBottom + 10000, 10000, 30000);
        return new DesktopIconPoint(parkX, parkY);
    }

    internal static DesktopIconPoint ClampRestoreCoordinate(
        DesktopIconPoint savedPoint,
        int left,
        int top,
        int right,
        int bottom)
    {
        if (right <= left || bottom <= top)
        {
            return savedPoint;
        }

        if (!IsPointOffScreen(savedPoint, left, top, right, bottom) &&
            savedPoint.X >= left &&
            savedPoint.Y >= top &&
            savedPoint.X <= Math.Max(left, right - 32) &&
            savedPoint.Y <= Math.Max(top, bottom - 32))
        {
            return savedPoint;
        }

        int maxX = Math.Max(left + 24, right - 96);
        int maxY = Math.Max(top + 24, bottom - 96);
        return new DesktopIconPoint(
            Math.Clamp(savedPoint.X, left + 24, maxX),
            Math.Clamp(savedPoint.Y, top + 24, maxY));
    }

    private static void SyncOnStaThreadLocked(
        HashSet<string> desiredParkedPaths,
        ParkedDesktopIconLedger ledger)
    {
        if (!TryAcquireDesktopView(out DesktopViewHandles handles))
        {
            return;
        }

        bool ledgerChanged = false;
        try
        {
            if (handles.ListViewHwnd != 0 && IsListViewInlineRenameActive(handles.ListViewHwnd))
            {
                return;
            }

            // Ensure the native desktop icon layer itself is visible when Route B is active
            // so Shell items ("This PC", "Recycle Bin", etc.) and released files stay visible.
            if (desiredParkedPaths.Count > 0 &&
                handles.FolderView2 != 0 &&
                TryGetFolderFlags(handles.FolderView2, out uint initialFlags) &&
                (initialFlags & FwfNoIcons) != 0)
            {
                _ = TrySetFolderFlags(handles.FolderView2, FwfNoIcons, 0);
            }

            if (!TryGetViewBounds(handles, out NativeRect viewBounds))
            {
                viewBounds = new NativeRect { Left = 0, Top = 0, Right = 3840, Bottom = 2160 };
            }

            var ledgerByPath = new Dictionary<string, ParkedDesktopIconEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (ParkedDesktopIconEntry entry in ledger.ParkedIcons)
            {
                string? norm = TryNormalizePath(entry.Path);
                if (!string.IsNullOrEmpty(norm))
                {
                    entry.Path = norm;
                    ledgerByPath[norm] = entry;
                }
            }

            var pathsToRestore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string parkedPath in ledgerByPath.Keys)
            {
                if (!desiredParkedPaths.Contains(parkedPath))
                {
                    pathsToRestore.Add(parkedPath);
                }
            }

            var interestingPaths = new HashSet<string>(desiredParkedPaths, StringComparer.OrdinalIgnoreCase);
            interestingPaths.UnionWith(pathsToRestore);

            List<MatchedDesktopViewItem> matched = EnumerateDesktopFileItemsByIndex(
                handles.FolderView,
                handles.ShellFolder,
                interestingPaths);

            try
            {
                var matchedByPath = new Dictionary<string, MatchedDesktopViewItem>(StringComparer.OrdinalIgnoreCase);
                foreach (MatchedDesktopViewItem item in matched)
                {
                    matchedByPath[item.Path] = item;
                }

                // 1. Restore items that are no longer in any virtual box (e.g. released to desktop,
                //    closed box, dissolved, or app exit).
                var restoreTargets = new List<(MatchedDesktopViewItem ViewItem, DesktopIconPoint TargetPoint)>();
                foreach (string restorePath in pathsToRestore.ToArray())
                {
                    if (!matchedByPath.TryGetValue(restorePath, out MatchedDesktopViewItem viewItem))
                    {
                        // File was deleted or moved away from Desktop; drop stale ledger entry.
                        if (ledgerByPath.Remove(restorePath))
                        {
                            ledgerChanged = true;
                        }
                        continue;
                    }

                    ParkedDesktopIconEntry entry = ledgerByPath[restorePath];
                    DesktopIconPoint safePoint = ClampRestoreCoordinate(
                        new DesktopIconPoint(entry.OriginalX, entry.OriginalY),
                        viewBounds.Left,
                        viewBounds.Top,
                        viewBounds.Right,
                        viewBounds.Bottom);
                    restoreTargets.Add((viewItem, safePoint));
                }

                if (restoreTargets.Count > 0)
                {
                    ApplyPositionsWithFallback(
                        handles,
                        restoreTargets,
                        expectOffScreen: false,
                        viewBounds,
                        ledger,
                        ref ledgerChanged);

                    foreach ((MatchedDesktopViewItem viewItem, _) in restoreTargets)
                    {
                        if (ledgerByPath.Remove(viewItem.Path))
                        {
                            ledgerChanged = true;
                        }
                    }
                }

                // 2. Park items that belong to active virtual boxes and are currently visible on-screen.
                DesktopIconPoint parkPoint = ComputeParkCoordinate(
                    viewBounds.Left,
                    viewBounds.Top,
                    viewBounds.Right,
                    viewBounds.Bottom);

                var parkTargets = new List<(MatchedDesktopViewItem ViewItem, DesktopIconPoint TargetPoint)>();
                foreach (string desiredPath in desiredParkedPaths)
                {
                    if (!matchedByPath.TryGetValue(desiredPath, out MatchedDesktopViewItem viewItem))
                    {
                        continue;
                    }

                    bool alreadyOffScreen = IsPointOffScreen(
                        viewItem.CurrentPoint,
                        viewBounds.Left,
                        viewBounds.Top,
                        viewBounds.Right,
                        viewBounds.Bottom);

                    if (!alreadyOffScreen)
                    {
                        // Preserve the first-captured on-screen original position so repeated
                        // re-parks never lose the user's true original desktop slot.
                        if (!ledgerByPath.ContainsKey(desiredPath))
                        {
                            ledgerByPath[desiredPath] = new ParkedDesktopIconEntry
                            {
                                Path = desiredPath,
                                OriginalX = viewItem.CurrentPoint.X,
                                OriginalY = viewItem.CurrentPoint.Y
                            };
                            ledgerChanged = true;
                        }

                        parkTargets.Add((viewItem, parkPoint));
                    }
                    else if (!ledgerByPath.ContainsKey(desiredPath))
                    {
                        // Already off-screen without a recorded origin: register a safe fallback
                        // origin so dissolving/exiting will always bring it back on-screen.
                        ledgerByPath[desiredPath] = new ParkedDesktopIconEntry
                        {
                            Path = desiredPath,
                            OriginalX = viewBounds.Left + 24,
                            OriginalY = viewBounds.Top + 24
                        };
                        ledgerChanged = true;
                    }
                }

                if (parkTargets.Count > 0)
                {
                    // Auto-Arrange blocks manual positioning; remember original state and disable it.
                    if (handles.FolderView2 != 0 &&
                        TryGetFolderFlags(handles.FolderView2, out uint flags) &&
                        (flags & FwfAutoArrange) != 0)
                    {
                        if (!ledger.AutoArrangeWasEnabled)
                        {
                            ledger.AutoArrangeWasEnabled = true;
                            ledgerChanged = true;
                        }

                        _ = TrySetFolderFlags(handles.FolderView2, FwfAutoArrange, 0);
                    }

                    ApplyPositionsWithFallback(
                        handles,
                        parkTargets,
                        expectOffScreen: true,
                        viewBounds,
                        ledger,
                        ref ledgerChanged);
                }

                // 3. When no parked icons remain, restore Desktop folder flags we temporarily changed.
                if (desiredParkedPaths.Count == 0 && ledgerByPath.Count == 0)
                {
                    if (ledger.SnapToGridWasDisabled)
                    {
                        if (handles.ListViewHwnd != 0)
                        {
                            _ = SetListViewSnapToGrid(handles.ListViewHwnd, enabled: true);
                        }
                        if (handles.FolderView2 != 0)
                        {
                            _ = TrySetFolderFlags(handles.FolderView2, FwfSnapToGrid, FwfSnapToGrid);
                        }
                        ledger.SnapToGridWasDisabled = false;
                        ledgerChanged = true;
                    }

                    if (ledger.AutoArrangeWasEnabled)
                    {
                        if (handles.FolderView2 != 0)
                        {
                            _ = TrySetFolderFlags(handles.FolderView2, FwfAutoArrange, FwfAutoArrange);
                        }
                        ledger.AutoArrangeWasEnabled = false;
                        ledgerChanged = true;
                    }
                }

                if (handles.ListViewHwnd != 0 && (restoreTargets.Count > 0 || parkTargets.Count > 0))
                {
                    _ = MonitorAndBackdropInterop.InvalidateRect(handles.ListViewHwnd, IntPtr.Zero, bErase: 1);
                }

                if (ledgerChanged)
                {
                    ledger.ParkedIcons = ledgerByPath.Values
                        .OrderBy(static e => e.Path, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    SaveLedgerLocked(ledger);
                }
            }
            finally
            {
                FreeChildPidls(matched);
            }
        }
        finally
        {
            handles.Release();
        }
    }

    private static void ApplyPositionsWithFallback(
        DesktopViewHandles handles,
        List<(MatchedDesktopViewItem ViewItem, DesktopIconPoint TargetPoint)> targets,
        bool expectOffScreen,
        NativeRect viewBounds,
        ParkedDesktopIconLedger ledger,
        ref bool ledgerChanged)
    {
        if (targets.Count == 0)
        {
            return;
        }

        // Tier 1: Official COM IFolderView::SelectAndPositionItems
        var pidls = new nint[targets.Count];
        var points = new NativePoint[targets.Count];
        for (int i = 0; i < targets.Count; i++)
        {
            pidls[i] = targets[i].ViewItem.ChildPidl;
            points[i] = new NativePoint
            {
                X = targets[i].TargetPoint.X,
                Y = targets[i].TargetPoint.Y
            };
        }

        nint* fvVtbl = *(nint**)handles.FolderView;
        // IFolderView::SelectAndPositionItems sits at slot 16.
        var selectAndPosition = (delegate* unmanaged[Stdcall]<
            nint,
            uint,
            nint*,
            NativePoint*,
            uint,
            int>)fvVtbl[16];

        fixed (nint* pPidls = pidls)
        fixed (NativePoint* pPoints = points)
        {
            _ = selectAndPosition(
                handles.FolderView,
                (uint)targets.Count,
                pPidls,
                pPoints,
                SvsiPositionItem);
        }

        // Verify whether Tier 1 actually achieved the desired visibility state.
        if (VerifyPlacement(handles.FolderView, targets[0].ViewItem.ChildPidl, expectOffScreen, viewBounds))
        {
            return;
        }

        // Tier 2: Direct SysListView32 LVM_SETITEMPOSITION (zero cross-process memory).
        // Needed on Windows 10/11 builds where CDefView::SelectAndPositionItems clamps
        // off-screen coordinates back into the monitor work area.
        if (handles.ListViewHwnd == 0)
        {
            return;
        }

        bool hadSnapToGrid = false;
        if (expectOffScreen)
        {
            hadSnapToGrid = IsListViewSnapToGridEnabled(handles.ListViewHwnd);
            if (hadSnapToGrid)
            {
                _ = SetListViewSnapToGrid(handles.ListViewHwnd, enabled: false);
            }
            if (handles.FolderView2 != 0 &&
                TryGetFolderFlags(handles.FolderView2, out uint folderFlags) &&
                (folderFlags & FwfSnapToGrid) != 0)
            {
                hadSnapToGrid = true;
                _ = TrySetFolderFlags(handles.FolderView2, FwfSnapToGrid, 0);
            }
        }

        SendListViewPositions(handles.ListViewHwnd, targets);

        if (expectOffScreen && hadSnapToGrid)
        {
            // Try restoring Snap-To-Grid so user's remaining visible desktop icons keep snapping;
            // only keep it disabled if re-enabling immediately pulls parked icons back on-screen.
            _ = SetListViewSnapToGrid(handles.ListViewHwnd, enabled: true);
            if (handles.FolderView2 != 0)
            {
                _ = TrySetFolderFlags(handles.FolderView2, FwfSnapToGrid, FwfSnapToGrid);
            }

            if (!VerifyPlacement(handles.FolderView, targets[0].ViewItem.ChildPidl, expectOffScreen: true, viewBounds))
            {
                _ = SetListViewSnapToGrid(handles.ListViewHwnd, enabled: false);
                if (handles.FolderView2 != 0)
                {
                    _ = TrySetFolderFlags(handles.FolderView2, FwfSnapToGrid, 0);
                }

                SendListViewPositions(handles.ListViewHwnd, targets);
                if (!ledger.SnapToGridWasDisabled)
                {
                    ledger.SnapToGridWasDisabled = true;
                    ledgerChanged = true;
                }
            }
        }
    }

    private static void SendListViewPositions(
        nint listViewHwnd,
        List<(MatchedDesktopViewItem ViewItem, DesktopIconPoint TargetPoint)> targets)
    {
        foreach ((MatchedDesktopViewItem viewItem, DesktopIconPoint pt) in targets)
        {
            int x = Math.Clamp(pt.X, -32000, 32000);
            int y = Math.Clamp(pt.Y, -32000, 32000);
            IntPtr lParam = (IntPtr)(nint)(uint)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
            _ = Win32Helper.SendMessageTimeout(
                listViewHwnd,
                LvmSetItemPosition,
                (UIntPtr)(uint)viewItem.ListViewIndex,
                lParam,
                SmtoAbortIfHung,
                150,
                out _);
        }
    }

    private static bool VerifyPlacement(
        nint folderView,
        nint sampleChildPidl,
        bool expectOffScreen,
        NativeRect viewBounds)
    {
        nint* fvVtbl = *(nint**)folderView;
        // IFolderView::GetItemPosition sits at slot 11.
        var getItemPosition = (delegate* unmanaged[Stdcall]<
            nint,
            nint,
            NativePoint*,
            int>)fvVtbl[11];

        NativePoint actual = default;
        if (getItemPosition(folderView, sampleChildPidl, &actual) < 0)
        {
            return false;
        }

        bool isOffScreen = IsPointOffScreen(
            new DesktopIconPoint(actual.X, actual.Y),
            viewBounds.Left,
            viewBounds.Top,
            viewBounds.Right,
            viewBounds.Bottom);
        return isOffScreen == expectOffScreen;
    }

    private static bool IsListViewSnapToGridEnabled(nint listViewHwnd)
    {
        IntPtr delivered = Win32Helper.SendMessageTimeout(
            listViewHwnd,
            LvmGetExtendedListViewStyle,
            UIntPtr.Zero,
            IntPtr.Zero,
            SmtoAbortIfHung,
            120,
            out UIntPtr exStyle);
        return delivered != IntPtr.Zero && ((uint)exStyle & LvsExSnapToGrid) != 0;
    }

    private static bool SetListViewSnapToGrid(nint listViewHwnd, bool enabled)
    {
        IntPtr delivered = Win32Helper.SendMessageTimeout(
            listViewHwnd,
            LvmSetExtendedListViewStyle,
            (UIntPtr)LvsExSnapToGrid,
            enabled ? (IntPtr)(int)LvsExSnapToGrid : IntPtr.Zero,
            SmtoAbortIfHung,
            150,
            out _);
        return delivered != IntPtr.Zero;
    }

    private static bool TryGetFolderFlags(nint folderView2, out uint flags)
    {
        flags = 0;
        if (folderView2 == 0)
        {
            return false;
        }

        nint* fv2Vtbl = *(nint**)folderView2;
        // IFolderView2::GetCurrentFolderFlags sits at slot 25.
        var getFlags = (delegate* unmanaged[Stdcall]<nint, uint*, int>)fv2Vtbl[25];
        uint value = 0;
        if (getFlags(folderView2, &value) < 0)
        {
            return false;
        }

        flags = value;
        return true;
    }

    private static bool TrySetFolderFlags(nint folderView2, uint mask, uint flags)
    {
        if (folderView2 == 0)
        {
            return false;
        }

        nint* fv2Vtbl = *(nint**)folderView2;
        // IFolderView2::SetCurrentFolderFlags sits at slot 24.
        var setFlags = (delegate* unmanaged[Stdcall]<nint, uint, uint, int>)fv2Vtbl[24];
        return setFlags(folderView2, mask, flags) >= 0;
    }

    private static bool TryGetViewBounds(DesktopViewHandles handles, out NativeRect bounds)
    {
        bounds = default;
        nint targetHwnd = handles.ListViewHwnd != 0 ? handles.ListViewHwnd : handles.DefViewHwnd;
        return targetHwnd != 0 &&
               GetClientRect(targetHwnd, out bounds) &&
               bounds.Right > bounds.Left &&
               bounds.Bottom > bounds.Top;
    }

    private static bool IsListViewInlineRenameActive(nint listViewHwnd)
    {
        if (listViewHwnd == 0 || !Win32Helper.IsWindowVisible(listViewHwnd))
        {
            return false;
        }

        IntPtr delivered = Win32Helper.SendMessageTimeout(
            listViewHwnd,
            LvmGetEditControl,
            UIntPtr.Zero,
            IntPtr.Zero,
            SmtoAbortIfHung,
            80,
            out UIntPtr editHandleValue);
        if (delivered == IntPtr.Zero || editHandleValue == UIntPtr.Zero)
        {
            return false;
        }

        return Win32Helper.IsWindowVisible((IntPtr)(nint)editHandleValue);
    }

    private static List<MatchedDesktopViewItem> EnumerateDesktopFileItemsByIndex(
        nint folderView,
        nint shellFolder,
        HashSet<string> targetPaths)
    {
        var matched = new List<MatchedDesktopViewItem>();
        if (targetPaths.Count == 0)
        {
            return matched;
        }

        nint* fvVtbl = *(nint**)folderView;
        // IFolderView::ItemCount sits at slot 7.
        var itemCountMethod = (delegate* unmanaged[Stdcall]<nint, uint, int*, int>)fvVtbl[7];
        // IFolderView::Item sits at slot 6.
        var itemMethod = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)fvVtbl[6];
        // IFolderView::GetItemPosition sits at slot 11.
        var getItemPosition = (delegate* unmanaged[Stdcall]<nint, nint, NativePoint*, int>)fvVtbl[11];

        int count = 0;
        if (itemCountMethod(folderView, SvgioAllView, &count) < 0 || count <= 0)
        {
            return matched;
        }

        nint* sfVtbl = *(nint**)shellFolder;
        // IShellFolder::GetDisplayNameOf sits at slot 11.
        var getDisplayNameOf = (delegate* unmanaged[Stdcall]<nint, nint, uint, StrRet*, int>)sfVtbl[11];

        char* pathBuffer = stackalloc char[2048];
        for (int index = 0; index < count; index++)
        {
            nint childPidl = 0;
            if (itemMethod(folderView, index, &childPidl) < 0 || childPidl == 0)
            {
                continue;
            }

            string? parsingPath = TryReadParsingPath(
                shellFolder,
                getDisplayNameOf,
                childPidl,
                pathBuffer,
                2048);
            if (!string.IsNullOrWhiteSpace(parsingPath) && targetPaths.Contains(parsingPath))
            {
                NativePoint pt = default;
                _ = getItemPosition(folderView, childPidl, &pt);
                matched.Add(new MatchedDesktopViewItem(
                    index,
                    parsingPath,
                    childPidl,
                    new DesktopIconPoint(pt.X, pt.Y)));
            }
            else
            {
                CoTaskMemFree(childPidl);
            }
        }

        return matched;
    }

    private static string? TryReadParsingPath(
        nint shellFolder,
        delegate* unmanaged[Stdcall]<nint, nint, uint, StrRet*, int> getDisplayNameOf,
        nint childPidl,
        char* buffer,
        uint bufferChars)
    {
        StrRet strRet = default;
        if (getDisplayNameOf(shellFolder, childPidl, ShgdnForParsing, &strRet) < 0)
        {
            return null;
        }

        buffer[0] = '\0';
        if (StrRetToBufW(ref strRet, childPidl, buffer, bufferChars) < 0)
        {
            return null;
        }

        string raw = new(buffer);
        // Shell virtual namespace items ("This PC", "Recycle Bin", "Network", "Control Panel")
        // start with "::" and are intentionally never matched or moved.
        if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("::", StringComparison.Ordinal))
        {
            return null;
        }

        return TryNormalizePath(raw);
    }

    private static void FreeChildPidls(List<MatchedDesktopViewItem> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].ChildPidl != 0)
            {
                CoTaskMemFree(items[i].ChildPidl);
            }
        }
    }

    private static string GetLedgerPath() =>
        Path.Combine(DeskBoxDataPathService.Current.DataDirectory, "virtual-desktop-parked-icons.json");

    private static ParkedDesktopIconLedger LoadLedgerLocked()
    {
        if (s_cachedLedger is not null)
        {
            return s_cachedLedger;
        }

        try
        {
            string path = GetLedgerPath();
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                s_cachedLedger = JsonSerializer.Deserialize(
                    json,
                    VirtualDesktopParkedIconJsonContext.Default.ParkedDesktopIconLedger)
                    ?? new ParkedDesktopIconLedger();
                return s_cachedLedger;
            }
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[VirtualDesktopParking] Failed to read parked ledger: {ex.Message}");
        }

        s_cachedLedger = new ParkedDesktopIconLedger();
        return s_cachedLedger;
    }

    private static void SaveLedgerLocked(ParkedDesktopIconLedger ledger)
    {
        s_cachedLedger = ledger;
        try
        {
            string path = GetLedgerPath();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (ledger.ParkedIcons.Count == 0 &&
                !ledger.AutoArrangeWasEnabled &&
                !ledger.SnapToGridWasDisabled)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                return;
            }

            string json = JsonSerializer.Serialize(
                ledger,
                VirtualDesktopParkedIconJsonContext.Default.ParkedDesktopIconLedger);
            File.WriteAllText(path, json);
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[VirtualDesktopParking] Failed to save parked ledger: {ex.Message}");
        }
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

    private static T RunBoundedSta<T>(
        string threadName,
        int timeoutMs,
        Func<T> action,
        T fallback)
    {
        var completion = new TaskCompletionSource<T>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            int initHr = CoInitializeEx(0, CoInitApartmentThreaded);
            bool shouldUninit = initHr is 0 or 1;
            try
            {
                completion.TrySetResult(action());
            }
            catch
            {
                completion.TrySetResult(fallback);
            }
            finally
            {
                if (shouldUninit)
                {
                    CoUninitialize();
                }
            }
        })
        {
            IsBackground = true,
            Name = threadName,
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();

        return completion.Task.Wait(Math.Max(200, timeoutMs))
            ? completion.Task.Result
            : fallback;
    }

    private struct DesktopViewHandles
    {
        public nint ShellWindows;
        public nint DesktopDispatch;
        public nint ServiceProvider;
        public nint ShellBrowser;
        public nint ShellView;
        public nint FolderView;
        public nint FolderView2;
        public nint ShellFolder;
        public nint DefViewHwnd;
        public nint ListViewHwnd;

        public void Release()
        {
            if (ShellFolder != 0) { Marshal.Release(ShellFolder); ShellFolder = 0; }
            if (FolderView2 != 0) { Marshal.Release(FolderView2); FolderView2 = 0; }
            if (FolderView != 0) { Marshal.Release(FolderView); FolderView = 0; }
            if (ShellView != 0) { Marshal.Release(ShellView); ShellView = 0; }
            if (ShellBrowser != 0) { Marshal.Release(ShellBrowser); ShellBrowser = 0; }
            if (ServiceProvider != 0) { Marshal.Release(ServiceProvider); ServiceProvider = 0; }
            if (DesktopDispatch != 0) { Marshal.Release(DesktopDispatch); DesktopDispatch = 0; }
            if (ShellWindows != 0) { Marshal.Release(ShellWindows); ShellWindows = 0; }
            DefViewHwnd = 0;
            ListViewHwnd = 0;
        }
    }

    private static bool TryAcquireDesktopView(out DesktopViewHandles handles)
    {
        handles = default;
        try
        {
            int hr = CoCreateInstance(
                in ClsidShellWindows,
                0,
                ClsctxLocalServer | ClsctxInprocServer,
                in IidIShellWindows,
                out handles.ShellWindows);
            if (hr < 0 || handles.ShellWindows == 0)
            {
                handles.Release();
                return false;
            }

            NativeVariant varLoc = default;
            NativeVariant varLocRoot = default;
            int desktopHwndInt = 0;
            nint* swVtbl = *(nint**)handles.ShellWindows;
            // IShellWindows::FindWindowSW sits at slot 15.
            var findWindowSw = (delegate* unmanaged[Stdcall]<
                nint,
                NativeVariant*,
                NativeVariant*,
                int,
                int*,
                int,
                nint*,
                int>)swVtbl[15];
            nint foundDesktop = 0;
            hr = findWindowSw(
                handles.ShellWindows,
                &varLoc,
                &varLocRoot,
                SwcDesktop,
                &desktopHwndInt,
                SwfoNeedDispatch,
                &foundDesktop);
            handles.DesktopDispatch = foundDesktop;
            if (hr < 0 || handles.DesktopDispatch == 0)
            {
                handles.Release();
                return false;
            }

            Guid iidSp = IidIServiceProvider;
            if (ComVtable.QueryInterface(
                    handles.DesktopDispatch,
                    ref iidSp,
                    out handles.ServiceProvider) < 0 ||
                handles.ServiceProvider == 0)
            {
                handles.Release();
                return false;
            }

            nint* spVtbl = *(nint**)handles.ServiceProvider;
            var queryService = (delegate* unmanaged[Stdcall]<
                nint,
                Guid*,
                Guid*,
                nint*,
                int>)spVtbl[3];
            Guid sidTopBrowser = SidSTopLevelBrowser;
            Guid iidShellBrowser = IidIShellBrowser;
            nint foundBrowser = 0;
            if (queryService(
                    handles.ServiceProvider,
                    &sidTopBrowser,
                    &iidShellBrowser,
                    &foundBrowser) < 0 ||
                foundBrowser == 0)
            {
                handles.Release();
                return false;
            }

            handles.ShellBrowser = foundBrowser;

            nint* sbVtbl = *(nint**)handles.ShellBrowser;
            var queryActiveShellView = (delegate* unmanaged[Stdcall]<
                nint,
                nint*,
                int>)sbVtbl[15];
            nint foundView = 0;
            if (queryActiveShellView(handles.ShellBrowser, &foundView) < 0 ||
                foundView == 0)
            {
                handles.Release();
                return false;
            }

            handles.ShellView = foundView;

            // IShellView::GetWindow (inherited from IOleWindow) sits at slot 3.
            nint* svVtbl = *(nint**)handles.ShellView;
            var getWindow = (delegate* unmanaged[Stdcall]<nint, nint*, int>)svVtbl[3];
            nint defViewHwnd = 0;
            if (getWindow(handles.ShellView, &defViewHwnd) >= 0 && defViewHwnd != 0)
            {
                handles.DefViewHwnd = defViewHwnd;
                handles.ListViewHwnd = FindWindowExW(defViewHwnd, 0, "SysListView32", null);
            }

            Guid iidFolderView = IidIFolderView;
            if (ComVtable.QueryInterface(
                    handles.ShellView,
                    ref iidFolderView,
                    out handles.FolderView) < 0 ||
                handles.FolderView == 0)
            {
                handles.Release();
                return false;
            }

            Guid iidFolderView2 = IidIFolderView2;
            _ = ComVtable.QueryInterface(
                handles.ShellView,
                ref iidFolderView2,
                out handles.FolderView2);

            nint* fvVtbl = *(nint**)handles.FolderView;
            // IFolderView::GetFolder sits at slot 5.
            var getFolder = (delegate* unmanaged[Stdcall]<
                nint,
                Guid*,
                nint*,
                int>)fvVtbl[5];
            Guid iidShellFolder = IidIShellFolder;
            nint foundFolder = 0;
            if (getFolder(handles.FolderView, &iidShellFolder, &foundFolder) < 0 ||
                foundFolder == 0)
            {
                handles.Release();
                return false;
            }

            handles.ShellFolder = foundFolder;
            return true;
        }
        catch
        {
            handles.Release();
            return false;
        }
    }
}
