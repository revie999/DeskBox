using DeskBox.Models;
using DeskBox.Platform;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Services;

/// <summary>
/// Self-contained virtual desktop partition engine for native DeskBox file widgets.
/// Allows multiple native file widgets to share the Windows Desktop (Personal + Public)
/// without moving physical files on disk, while keeping real shell icons, thumbnails,
/// Win11 context menus, QuickLook, and subfolder navigation intact.
/// Route B selectively parks only organized file/folder icons off-screen so system
/// Shell icons ("This PC", "Recycle Bin", etc.) and user-released files stay naturally
/// visible on the bare Windows desktop.
/// </summary>
public static class VirtualDesktopPartitionService
{
    public const string BucketMetadataKey = "virtualDesktopBucket";
    public const string PinnedPathsMetadataKey = "virtualDesktopPinnedPaths";
    public const string ReleasedPathsMetadataKey = "virtualDesktopReleasedPaths";
    public const string HideNativeIconsMetadataKey = "virtualDesktopHideNativeIcons";

    public const string BucketFolders = "Folders";
    public const string BucketShortcuts = DesktopOrganizationCategoryIds.Shortcuts;
    public const string BucketDocuments = DesktopOrganizationCategoryIds.Documents;
    public const string BucketImages = DesktopOrganizationCategoryIds.Images;
    public const string BucketDesign = DesktopOrganizationCategoryIds.Design;
    public const string BucketMedia = DesktopOrganizationCategoryIds.Media;
    public const string BucketPackages = DesktopOrganizationCategoryIds.Packages;
    public const string BucketOther = DesktopOrganizationCategoryIds.Other;
    public const string BucketCustom = "Custom";

    private const uint WmCommand = 0x0111;
    private static readonly UIntPtr ToggleDesktopIconsCommand = (UIntPtr)0x7402;
    private const uint SmtoAbortIfHung = 0x0002;

    private static bool s_hidNativeDesktopIconsForSession;

    public static readonly IReadOnlyList<string> AutoBucketOrder =
    [
        BucketFolders,
        BucketShortcuts,
        BucketDocuments,
        BucketImages,
        BucketDesign,
        BucketMedia,
        BucketPackages,
        BucketOther
    ];

    public static readonly IReadOnlyList<string> AllBuckets =
    [
        BucketFolders,
        BucketShortcuts,
        BucketDocuments,
        BucketImages,
        BucketDesign,
        BucketMedia,
        BucketPackages,
        BucketOther,
        BucketCustom
    ];

    private static readonly DesktopOrganizationClassifier s_classifier = new();

    public static bool IsChineseUi(LocalizationService? localization) =>
        localization?.CurrentCultureName?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;

    public static string GetBucketDisplayName(string bucketId, LocalizationService? localization = null)
    {
        bool zh = IsChineseUi(localization);
        return bucketId switch
        {
            BucketFolders => zh ? "文件夹" : "Folders",
            BucketShortcuts => zh ? "软件与快捷方式" : "Apps & Shortcuts",
            BucketDocuments => zh ? "文档" : "Documents",
            BucketImages => zh ? "图片" : "Images",
            BucketDesign => zh ? "设计文件" : "Design",
            BucketMedia => zh ? "音视频" : "Media",
            BucketPackages => zh ? "压缩与安装" : "Archives & Installers",
            BucketOther => zh ? "其他文件" : "Other Files",
            BucketCustom => zh ? "虚拟格子" : "Virtual Box",
            _ => bucketId
        };
    }

    public static string GetOneClickOrganizeLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "虚拟整理桌面"
            : "Virtual Organize Desktop";

    public static string GetCreateSingleBoxLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "新建虚拟格子"
            : "New Virtual Box";

    public static string GetCreateCustomBoxLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "新建虚拟格子"
            : "New Virtual Box";

    public static string GetToggleDesktopIconsLabel(LocalizationService? localization)
    {
        bool zh = IsChineseUi(localization);
        bool visible = AreNativeDesktopIconsVisible();
        return visible
            ? (zh ? "隐藏系统桌面图标" : "Hide Native Desktop Icons")
            : (zh ? "恢复系统桌面图标" : "Restore Native Desktop Icons");
    }

    public static string GetDissolveAllLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "解散虚拟格子"
            : "Dissolve Virtual Boxes";

    public static string GetBucketMenuTitle(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "虚拟格子分类"
            : "Virtual Box Category";

    public static string GetMoveToVirtualBoxLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "移至其他虚拟格子"
            : "Move to Virtual Box";

    public static string GetMoveToNewCustomBoxLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "新建虚拟格子并移入"
            : "New Virtual Box & Move Here";

    public static string GetReleaseToDesktopLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "移回原桌面"
            : "Release to Desktop";

    public static string GetResyncParkedIconsLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "重新隐藏已收纳图标"
            : "Re-hide Organized Icons";

    // ── Native Windows Desktop Icon Visibility & Selective Off-Screen Parking ─

    private static (IntPtr DefView, IntPtr ListView) FindDesktopIconWindows()
    {
        IntPtr progman = Win32Helper.FindWindow("Progman", null);
        IntPtr defView = FindDefViewChild(progman);
        if (defView == IntPtr.Zero)
        {
            Win32Helper.EnumWindows((hWnd, _) =>
            {
                IntPtr candidate = FindDefViewChild(hWnd);
                if (candidate != IntPtr.Zero)
                {
                    defView = candidate;
                    return false;
                }

                return true;
            }, IntPtr.Zero);
        }

        if (defView == IntPtr.Zero)
        {
            return (IntPtr.Zero, IntPtr.Zero);
        }

        IntPtr listView = Win32Helper.FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
        return (defView, listView);
    }

    private static IntPtr FindDefViewChild(IntPtr hostHwnd)
    {
        if (hostHwnd == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        IntPtr direct = Win32Helper.FindWindowEx(hostHwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (direct != IntPtr.Zero)
        {
            return direct;
        }

        IntPtr childWorker = Win32Helper.FindWindowEx(hostHwnd, IntPtr.Zero, "WorkerW", null);
        while (childWorker != IntPtr.Zero)
        {
            IntPtr nested = Win32Helper.FindWindowEx(childWorker, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (nested != IntPtr.Zero)
            {
                return nested;
            }

            childWorker = Win32Helper.FindWindowEx(hostHwnd, childWorker, "WorkerW", null);
        }

        return IntPtr.Zero;
    }

    public static bool AreNativeDesktopIconsVisible()
    {
        try
        {
            (_, IntPtr listView) = FindDesktopIconWindows();
            return listView != IntPtr.Zero && Win32Helper.IsWindowVisible(listView);
        }
        catch
        {
            return true;
        }
    }

    public static bool SetNativeDesktopIconsVisible(bool visible, bool trackForSessionRestore = false)
    {
        try
        {
            (IntPtr defView, IntPtr listView) = FindDesktopIconWindows();
            if (defView == IntPtr.Zero || listView == IntPtr.Zero)
            {
                return false;
            }

            bool currentlyVisible = Win32Helper.IsWindowVisible(listView);
            if (currentlyVisible == visible)
            {
                if (!visible && trackForSessionRestore)
                {
                    s_hidNativeDesktopIconsForSession = true;
                }
                else if (visible)
                {
                    s_hidNativeDesktopIconsForSession = false;
                }

                return true;
            }

            Win32Helper.SendMessageTimeout(
                defView,
                WmCommand,
                ToggleDesktopIconsCommand,
                IntPtr.Zero,
                SmtoAbortIfHung,
                1000,
                out _);

            if (!visible && trackForSessionRestore)
            {
                s_hidNativeDesktopIconsForSession = true;
            }
            else if (visible)
            {
                s_hidNativeDesktopIconsForSession = false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void ToggleNativeDesktopIconsVisible()
    {
        bool currentlyVisible = AreNativeDesktopIconsVisible();
        SetNativeDesktopIconsVisible(!currentlyVisible, trackForSessionRestore: currentlyVisible);
    }

    public static void RestoreNativeDesktopIconsOnExit(IReadOnlyList<WidgetConfig>? allWidgets = null)
    {
        try
        {
            VirtualDesktopIconParkingInterop.RestoreAllParkedIcons(timeoutMs: 2500);
        }
        catch
        {
        }

        bool shouldRestoreWholeLayer = s_hidNativeDesktopIconsForSession ||
            (allWidgets is not null && HasAnyVirtualWidgetRequestingHiddenIcons(allWidgets));
        if (shouldRestoreWholeLayer)
        {
            SetNativeDesktopIconsVisible(visible: true, trackForSessionRestore: false);
        }
    }

    public static bool HasAnyVirtualWidgetRequestingHiddenIcons(IReadOnlyList<WidgetConfig> allWidgets) =>
        allWidgets.Any(w =>
            !w.IsDisabled &&
            IsVirtualDesktopWidget(w) &&
            w.Metadata is not null &&
            w.Metadata.TryGetValue(HideNativeIconsMetadataKey, out string? flag) &&
            string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase));

    public static void SetHideNativeIconsFlag(WidgetConfig config, bool hide)
    {
        config.Metadata ??= [];
        if (hide)
        {
            config.Metadata[HideNativeIconsMetadataKey] = "true";
        }
        else
        {
            config.Metadata.Remove(HideNativeIconsMetadataKey);
        }
    }

    /// <summary>
    /// Schedules a debounced background sync that parks off-screen ONLY the desktop files/folders
    /// currently organized inside active virtual desktop boxes, and restores any other previously
    /// parked icons back to their original desktop coordinates.
    /// </summary>
    public static void ScheduleSyncNativeDesktopIconParking(
        IReadOnlyList<WidgetConfig> allWidgets,
        Func<string, bool>? isDeleted = null,
        int delayMs = 220)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WidgetConfig[] activeVirtualSnapshot = SnapshotVirtualWidgets(allWidgets, isDeleted);
        if (activeVirtualSnapshot.Length == 0 && !VirtualDesktopIconParkingInterop.HasPersistedParkedIcons())
        {
            return;
        }

        VirtualDesktopIconParkingInterop.ScheduleSyncParkedIcons(
            () =>
            {
                if (activeVirtualSnapshot.Length == 0)
                {
                    return [];
                }

                IReadOnlyList<WidgetItem> desktopItems = EnumerateDesktopEntriesLightweight();
                return ComputeAllVirtualizedDesktopPaths(activeVirtualSnapshot, desktopItems);
            },
            delayMs);
    }

    /// <summary>
    /// Synchronously restores all selectively parked icons back to their original desktop positions
    /// and re-enables any desktop flags (Auto-Arrange / Snap-to-Grid) temporarily disabled for parking.
    /// </summary>
    public static void RestoreAllSelectivelyParkedIcons(int timeoutMs = 2500)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        VirtualDesktopIconParkingInterop.RestoreAllParkedIcons(timeoutMs);
    }

    private static WidgetConfig[] SnapshotVirtualWidgets(
        IReadOnlyList<WidgetConfig> allWidgets,
        Func<string, bool>? isDeleted)
    {
        var snapshot = new List<WidgetConfig>();
        foreach (WidgetConfig widget in allWidgets)
        {
            if (widget.IsDisabled ||
                (isDeleted is not null && isDeleted(widget.Id)) ||
                !IsVirtualDesktopWidget(widget))
            {
                continue;
            }

            // Copy only the fields needed for pure off-thread partition computation.
            snapshot.Add(new WidgetConfig
            {
                Id = widget.Id,
                WidgetKind = widget.WidgetKind,
                MappedFolderPath = widget.MappedFolderPath,
                IsDisabled = widget.IsDisabled,
                Metadata = widget.Metadata is null
                    ? null
                    : new Dictionary<string, string>(widget.Metadata, StringComparer.Ordinal)
            });
        }

        return snapshot.ToArray();
    }

    private static IReadOnlyList<WidgetItem> EnumerateDesktopEntriesLightweight()
    {
        var (userDesktop, publicDesktop) = FileService.GetDesktopPaths();
        var items = new List<WidgetItem>(64);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AppendDirectoryEntriesLightweight(userDesktop, items, seenPaths);
        if (!string.IsNullOrWhiteSpace(publicDesktop) && !PathsEqual(userDesktop, publicDesktop))
        {
            AppendDirectoryEntriesLightweight(publicDesktop, items, seenPaths);
        }

        return items;
    }

    private static void AppendDirectoryEntriesLightweight(
        string directoryPath,
        List<WidgetItem> target,
        HashSet<string> seenPaths)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return;
        }

        try
        {
            foreach (string entryPath in Directory.EnumerateFileSystemEntries(directoryPath))
            {
                string name = Path.GetFileName(entryPath);
                if (string.IsNullOrWhiteSpace(name) ||
                    string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string normalized = NormalizePath(entryPath);
                if (string.IsNullOrEmpty(normalized) || !seenPaths.Add(normalized))
                {
                    continue;
                }

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(normalized);
                }
                catch
                {
                    continue;
                }

                if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                {
                    continue;
                }

                bool isFolder = (attrs & FileAttributes.Directory) != 0;
                target.Add(new WidgetItem
                {
                    Name = name,
                    Path = normalized,
                    IsFolder = isFolder
                });
            }
        }
        catch
        {
        }
    }

    // ── Virtual Bucket, Pinned & Released Mapping Metadata ─────────────────

    public static string? GetBucket(WidgetConfig? config)
    {
        if (config?.Metadata is null)
        {
            return null;
        }

        if (!config.Metadata.TryGetValue(BucketMetadataKey, out string? raw) ||
            string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        return AllBuckets.FirstOrDefault(b => string.Equals(b, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsVirtualDesktopWidget(WidgetConfig? config) =>
        config is { WidgetKind: WidgetKind.File } &&
        !string.IsNullOrWhiteSpace(GetBucket(config));

    public static bool IsMappedToDesktop(WidgetConfig? config)
    {
        if (config is not { WidgetKind: WidgetKind.File } ||
            string.IsNullOrWhiteSpace(config.MappedFolderPath))
        {
            return false;
        }

        var (userDesktop, _) = FileService.GetDesktopPaths();
        return PathsEqual(config.MappedFolderPath, userDesktop);
    }

    public static void SetBucket(WidgetConfig config, string? bucketId)
    {
        config.Metadata ??= [];
        if (string.IsNullOrWhiteSpace(bucketId))
        {
            config.Metadata.Remove(BucketMetadataKey);
            config.Metadata.Remove(PinnedPathsMetadataKey);
            config.Metadata.Remove(ReleasedPathsMetadataKey);
            config.Metadata.Remove(HideNativeIconsMetadataKey);
            return;
        }

        string resolved = AllBuckets.FirstOrDefault(b => string.Equals(b, bucketId.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? BucketOther;
        config.Metadata[BucketMetadataKey] = resolved;
    }

    public static HashSet<string> GetPinnedPaths(WidgetConfig? config) =>
        ReadPathSetMetadata(config, PinnedPathsMetadataKey);

    public static void SetPinnedPaths(WidgetConfig config, IEnumerable<string> paths) =>
        WritePathSetMetadata(config, PinnedPathsMetadataKey, paths);

    public static void ClearPinnedPaths(WidgetConfig config)
    {
        config.Metadata?.Remove(PinnedPathsMetadataKey);
    }

    public static HashSet<string> GetReleasedPaths(WidgetConfig? config) =>
        ReadPathSetMetadata(config, ReleasedPathsMetadataKey);

    public static void SetReleasedPaths(WidgetConfig config, IEnumerable<string> paths) =>
        WritePathSetMetadata(config, ReleasedPathsMetadataKey, paths);

    public static HashSet<string> GetAllReleasedPaths(IReadOnlyList<WidgetConfig> allWidgets)
    {
        var released = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (WidgetConfig widget in allWidgets)
        {
            if (widget.IsDisabled || !IsVirtualDesktopWidget(widget))
            {
                continue;
            }

            foreach (string path in GetReleasedPaths(widget))
            {
                released.Add(path);
            }
        }

        return released;
    }

    private static HashSet<string> ReadPathSetMetadata(WidgetConfig? config, string key)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (config?.Metadata is null ||
            !config.Metadata.TryGetValue(key, out string? raw) ||
            string.IsNullOrWhiteSpace(raw))
        {
            return result;
        }

        foreach (string line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string normalized = NormalizePath(line);
            if (!string.IsNullOrEmpty(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    private static void WritePathSetMetadata(WidgetConfig config, string key, IEnumerable<string> paths)
    {
        config.Metadata ??= [];
        string[] normalized = paths
            .Select(NormalizePath)
            .Where(static p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalized.Length == 0)
        {
            config.Metadata.Remove(key);
        }
        else
        {
            config.Metadata[key] = string.Join('\n', normalized);
        }
    }

    public static string ClassifyDesktopItem(WidgetItem item)
    {
        if (item.IsFolder)
        {
            return BucketFolders;
        }

        return s_classifier.Classify(item.Path).CategoryId;
    }

    public static bool IsDesktopDirectChild(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            string fullPath = NormalizePath(path);
            string? parent = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(parent))
            {
                return false;
            }

            var (userDesktop, publicDesktop) = FileService.GetDesktopPaths();
            return PathsEqual(parent, userDesktop) ||
                   (!string.IsNullOrWhiteSpace(publicDesktop) && PathsEqual(parent, publicDesktop));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Filters enumerated Desktop + Public Desktop items for a specific virtual desktop widget.
    /// Excludes any items explicitly released back to the native desktop, and guarantees zero
    /// accidental hiding for remaining items via fallback into an active "Other" box.
    /// </summary>
    public static IReadOnlyList<WidgetItem> FilterItemsForWidget(
        WidgetConfig target,
        IReadOnlyList<WidgetConfig> allWidgets,
        IReadOnlyList<WidgetItem> desktopItems)
    {
        string? targetBucket = GetBucket(target);
        if (string.IsNullOrWhiteSpace(targetBucket))
        {
            return desktopItems;
        }

        HashSet<string> targetPinned = GetPinnedPaths(target);
        var otherPinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allReleased = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeAutoBuckets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            targetBucket
        };

        foreach (WidgetConfig widget in allWidgets)
        {
            if (widget.IsDisabled || !IsVirtualDesktopWidget(widget))
            {
                continue;
            }

            foreach (string released in GetReleasedPaths(widget))
            {
                allReleased.Add(released);
            }

            string? siblingBucket = GetBucket(widget);
            if (!string.IsNullOrWhiteSpace(siblingBucket) &&
                !string.Equals(siblingBucket, BucketCustom, StringComparison.OrdinalIgnoreCase))
            {
                activeAutoBuckets.Add(siblingBucket);
            }

            if (string.Equals(widget.Id, target.Id, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (string pinned in GetPinnedPaths(widget))
            {
                otherPinned.Add(pinned);
            }
        }

        bool isCustomBox = string.Equals(targetBucket, BucketCustom, StringComparison.OrdinalIgnoreCase);
        bool isOtherBox = string.Equals(targetBucket, BucketOther, StringComparison.OrdinalIgnoreCase);

        var filtered = new List<WidgetItem>(desktopItems.Count);
        foreach (WidgetItem item in desktopItems)
        {
            string normalizedPath = NormalizePath(item.Path);
            if (allReleased.Contains(normalizedPath))
            {
                continue;
            }

            if (targetPinned.Contains(normalizedPath))
            {
                filtered.Add(item);
                continue;
            }

            if (otherPinned.Contains(normalizedPath))
            {
                continue;
            }

            if (isCustomBox)
            {
                continue;
            }

            string autoBucket = ClassifyDesktopItem(item);
            if (string.Equals(autoBucket, targetBucket, StringComparison.OrdinalIgnoreCase))
            {
                filtered.Add(item);
                continue;
            }

            if (isOtherBox && !activeAutoBuckets.Contains(autoBucket))
            {
                filtered.Add(item);
            }
        }

        return filtered;
    }

    /// <summary>
    /// Computes the exact union of desktop file/folder paths displayed inside all active
    /// virtual desktop widgets. Only paths in this set should be selectively parked off-screen.
    /// </summary>
    public static HashSet<string> ComputeAllVirtualizedDesktopPaths(
        IReadOnlyList<WidgetConfig> allWidgets,
        IReadOnlyList<WidgetItem> desktopItems)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (WidgetConfig widget in allWidgets)
        {
            if (widget.IsDisabled || !IsVirtualDesktopWidget(widget))
            {
                continue;
            }

            foreach (WidgetItem item in FilterItemsForWidget(widget, allWidgets, desktopItems))
            {
                string normalized = NormalizePath(item.Path);
                if (!string.IsNullOrEmpty(normalized))
                {
                    result.Add(normalized);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Virtually assigns desktop paths to <paramref name="target"/> without moving any physical file.
    /// Removes those paths from any sibling virtual desktop widget's pinned list and from any
    /// released-to-desktop exclusion list so each item lives cleanly in one virtual box.
    /// </summary>
    public static IReadOnlyList<WidgetConfig> AssignPathsToVirtualWidget(
        WidgetConfig target,
        IReadOnlyList<WidgetConfig> allWidgets,
        IEnumerable<string> paths)
    {
        string[] normalizedIncoming = paths
            .Select(NormalizePath)
            .Where(static p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedIncoming.Length == 0)
        {
            return [];
        }

        var modified = new List<WidgetConfig>();
        HashSet<string> targetPinned = GetPinnedPaths(target);
        HashSet<string> targetReleased = GetReleasedPaths(target);
        bool targetPinnedChanged = false;
        bool targetReleasedChanged = false;
        foreach (string path in normalizedIncoming)
        {
            if (targetPinned.Add(path))
            {
                targetPinnedChanged = true;
            }

            if (targetReleased.Remove(path))
            {
                targetReleasedChanged = true;
            }
        }

        if (targetPinnedChanged)
        {
            SetPinnedPaths(target, targetPinned);
        }

        if (targetReleasedChanged)
        {
            SetReleasedPaths(target, targetReleased);
        }

        if (targetPinnedChanged || targetReleasedChanged)
        {
            modified.Add(target);
        }

        foreach (WidgetConfig sibling in allWidgets)
        {
            if (string.Equals(sibling.Id, target.Id, StringComparison.Ordinal) ||
                !IsVirtualDesktopWidget(sibling))
            {
                continue;
            }

            HashSet<string> siblingPinned = GetPinnedPaths(sibling);
            HashSet<string> siblingReleased = GetReleasedPaths(sibling);
            bool siblingPinnedChanged = false;
            bool siblingReleasedChanged = false;
            foreach (string path in normalizedIncoming)
            {
                if (siblingPinned.Remove(path))
                {
                    siblingPinnedChanged = true;
                }

                if (siblingReleased.Remove(path))
                {
                    siblingReleasedChanged = true;
                }
            }

            if (siblingPinnedChanged)
            {
                SetPinnedPaths(sibling, siblingPinned);
            }

            if (siblingReleasedChanged)
            {
                SetReleasedPaths(sibling, siblingReleased);
            }

            if (siblingPinnedChanged || siblingReleasedChanged)
            {
                modified.Add(sibling);
            }
        }

        return modified;
    }

    /// <summary>
    /// Releases desktop paths from all virtual boxes back to the bare Windows desktop without
    /// moving any physical file on disk.
    /// </summary>
    public static IReadOnlyList<WidgetConfig> ReleasePathsToDesktop(
        IReadOnlyList<WidgetConfig> allWidgets,
        IEnumerable<string> paths)
    {
        string[] normalizedIncoming = paths
            .Select(NormalizePath)
            .Where(static p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedIncoming.Length == 0)
        {
            return [];
        }

        HashSet<string> mergedReleased = GetAllReleasedPaths(allWidgets);
        foreach (string path in normalizedIncoming)
        {
            mergedReleased.Add(path);
        }

        var modified = new List<WidgetConfig>();
        foreach (WidgetConfig widget in allWidgets)
        {
            if (widget.IsDisabled || !IsVirtualDesktopWidget(widget))
            {
                continue;
            }

            HashSet<string> pinned = GetPinnedPaths(widget);
            bool changed = false;
            foreach (string path in normalizedIncoming)
            {
                if (pinned.Remove(path))
                {
                    changed = true;
                }
            }

            if (changed)
            {
                SetPinnedPaths(widget, pinned);
            }

            HashSet<string> currentReleased = GetReleasedPaths(widget);
            if (!currentReleased.SetEquals(mergedReleased))
            {
                SetReleasedPaths(widget, mergedReleased);
                changed = true;
            }

            if (changed)
            {
                modified.Add(widget);
            }
        }

        return modified;
    }

    public static IReadOnlyList<string> ComputeActiveBucketsForDesktop(IReadOnlyList<WidgetItem> desktopItems)
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (WidgetItem item in desktopItems)
        {
            present.Add(ClassifyDesktopItem(item));
        }

        var ordered = new List<string>();
        foreach (string bucket in AutoBucketOrder)
        {
            if (present.Contains(bucket))
            {
                ordered.Add(bucket);
            }
        }

        if (ordered.Count == 0)
        {
            ordered.Add(BucketShortcuts);
            ordered.Add(BucketDocuments);
            ordered.Add(BucketFolders);
            ordered.Add(BucketOther);
        }

        return ordered;
    }

    // ── WinUI 3 Menu Builders ──────────────────────────────────────────────

    public static MenuFlyoutSubItem BuildVirtualCategoryMenuSubItem(
        WidgetConfig config,
        LocalizationService localization,
        Action<string?> onSelectBucket,
        Action onClearPinned,
        Action? onResyncParkedIcons = null)
    {
        bool zh = IsChineseUi(localization);
        string? currentBucket = GetBucket(config);
        var sub = new MenuFlyoutSubItem
        {
            Text = GetBucketMenuTitle(localization),
            Icon = new FontIcon { Glyph = "\uE8A9" }
        };

        foreach (string bucket in AllBuckets)
        {
            string capturedBucket = bucket;
            var item = new ToggleMenuFlyoutItem
            {
                Text = GetBucketDisplayName(bucket, localization),
                IsChecked = string.Equals(currentBucket, bucket, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) => onSelectBucket(capturedBucket);
            sub.Items.Add(item);
        }

        sub.Items.Add(new MenuFlyoutSeparator());

        var showAllItem = new ToggleMenuFlyoutItem
        {
            Text = zh ? "显示全部桌面文件（取消虚拟筛选）" : "Show All Desktop Files (Disable Filter)",
            IsChecked = string.IsNullOrWhiteSpace(currentBucket)
        };
        showAllItem.Click += (_, _) => onSelectBucket(null);
        sub.Items.Add(showAllItem);

        if (GetPinnedPaths(config).Count > 0)
        {
            var clearPinnedItem = new MenuFlyoutItem
            {
                Text = zh ? "重置手动拖入归属" : "Reset Manually Dragged Items",
                Icon = new FontIcon { Glyph = "\uE777" }
            };
            clearPinnedItem.Click += (_, _) => onClearPinned();
            sub.Items.Add(clearPinnedItem);
        }

        if (onResyncParkedIcons is not null && !string.IsNullOrWhiteSpace(currentBucket))
        {
            var resyncItem = new MenuFlyoutItem
            {
                Text = GetResyncParkedIconsLabel(localization),
                Icon = new FontIcon { Glyph = "\uE72C" }
            };
            resyncItem.Click += (_, _) => onResyncParkedIcons();
            sub.Items.Add(resyncItem);
        }

        return sub;
    }

    public static MenuFlyoutSubItem? BuildMoveToVirtualBoxSubItem(
        WidgetConfig currentWidget,
        IReadOnlyList<WidgetConfig> allWidgets,
        LocalizationService localization,
        Action<string> onMoveToWidgetId,
        Action onMoveToNewCustomBox)
    {
        if (!IsVirtualDesktopWidget(currentWidget))
        {
            return null;
        }

        var sub = new MenuFlyoutSubItem
        {
            Text = GetMoveToVirtualBoxLabel(localization),
            Icon = new FontIcon { Glyph = "\uE8AB" }
        };

        WidgetConfig[] targets = allWidgets
            .Where(w =>
                !w.IsDisabled &&
                !string.Equals(w.Id, currentWidget.Id, StringComparison.Ordinal) &&
                IsVirtualDesktopWidget(w))
            .ToArray();

        foreach (WidgetConfig target in targets)
        {
            string capturedId = target.Id;
            var item = new MenuFlyoutItem
            {
                Text = target.Name,
                Icon = new FontIcon { Glyph = "\uE8B7" }
            };
            item.Click += (_, _) => onMoveToWidgetId(capturedId);
            sub.Items.Add(item);
        }

        if (targets.Length > 0)
        {
            sub.Items.Add(new MenuFlyoutSeparator());
        }

        var createAndMove = new MenuFlyoutItem
        {
            Text = GetMoveToNewCustomBoxLabel(localization),
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        createAndMove.Click += (_, _) => onMoveToNewCustomBox();
        sub.Items.Add(createAndMove);

        return sub;
    }

    public static MenuFlyoutItem BuildReleaseToDesktopMenuItem(
        LocalizationService localization,
        Action onReleaseToDesktop)
    {
        var item = new MenuFlyoutItem
        {
            Text = GetReleaseToDesktopLabel(localization),
            Icon = new FontIcon { Glyph = "\uE8A7" }
        };
        item.Click += (_, _) => onReleaseToDesktop();
        return item;
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch
        {
            return path.Trim().TrimEnd('\\', '/');
        }
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);
    }
}
