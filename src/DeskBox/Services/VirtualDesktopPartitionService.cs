using DeskBox.Models;
using DeskBox.Platform;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Services;

/// <summary>
/// Self-contained virtual desktop partition engine for native DeskBox file widgets.
/// Allows multiple native file widgets to share the Windows Desktop (Personal + Public)
/// without moving physical files on disk, while keeping real shell icons, thumbnails,
/// Win11 context menus, QuickLook, and subfolder navigation intact.
/// </summary>
public static class VirtualDesktopPartitionService
{
    public const string BucketMetadataKey = "virtualDesktopBucket";
    public const string PinnedPathsMetadataKey = "virtualDesktopPinnedPaths";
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
            BucketCustom => zh ? "自定义虚拟盒" : "Custom Virtual Box",
            _ => bucketId
        };
    }

    public static string GetOneClickOrganizeLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "一键虚拟整理桌面（不移动文件）"
            : "Virtual Organize Desktop (No File Move)";

    public static string GetCreateSingleBoxLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "新建虚拟桌面格子"
            : "New Virtual Desktop Box";

    public static string GetCreateCustomBoxLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "新建自定义虚拟格子"
            : "New Custom Virtual Box";

    public static string GetToggleDesktopIconsLabel(LocalizationService? localization)
    {
        bool zh = IsChineseUi(localization);
        bool visible = AreNativeDesktopIconsVisible();
        return visible
            ? (zh ? "隐藏系统桌面图标" : "Hide Native Desktop Icons")
            : (zh ? "恢复显示系统桌面图标" : "Restore Native Desktop Icons");
    }

    public static string GetDissolveAllLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "解散全部虚拟格子（恢复原桌面）"
            : "Dissolve Virtual Boxes (Restore Desktop)";

    public static string GetBucketMenuTitle(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "虚拟桌面分类"
            : "Virtual Desktop Category";

    public static string GetMoveToVirtualBoxLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "虚拟移至其他格子"
            : "Move Virtually To Box";

    public static string GetMoveToNewCustomBoxLabel(LocalizationService? localization) =>
        IsChineseUi(localization)
            ? "新建自定义虚拟盒并移入"
            : "New Custom Virtual Box & Move Here";

    // ── Native Windows Desktop Icon Visibility (No DLL Injection) ──────────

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
        bool shouldRestore = s_hidNativeDesktopIconsForSession ||
            (allWidgets is not null && HasAnyVirtualWidgetRequestingHiddenIcons(allWidgets));
        if (shouldRestore)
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

    // ── Virtual Bucket & Pinned Mapping Metadata ───────────────────────────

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
            config.Metadata.Remove(HideNativeIconsMetadataKey);
            return;
        }

        string resolved = AllBuckets.FirstOrDefault(b => string.Equals(b, bucketId.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? BucketOther;
        config.Metadata[BucketMetadataKey] = resolved;
    }

    public static HashSet<string> GetPinnedPaths(WidgetConfig? config)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (config?.Metadata is null ||
            !config.Metadata.TryGetValue(PinnedPathsMetadataKey, out string? raw) ||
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

    public static void SetPinnedPaths(WidgetConfig config, IEnumerable<string> paths)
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
            config.Metadata.Remove(PinnedPathsMetadataKey);
        }
        else
        {
            config.Metadata[PinnedPathsMetadataKey] = string.Join('\n', normalized);
        }
    }

    public static void ClearPinnedPaths(WidgetConfig config)
    {
        config.Metadata?.Remove(PinnedPathsMetadataKey);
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
    /// Guarantees zero data hiding: any desktop item whose auto-category has no active virtual widget
    /// falls back into an active "Other" virtual widget if one exists.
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
    /// Virtually assigns desktop paths to <paramref name="target"/> without moving any physical file.
    /// Removes those paths from any sibling virtual desktop widget's pinned list so each item
    /// lives cleanly in one virtual box.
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
        bool targetChanged = false;
        foreach (string path in normalizedIncoming)
        {
            if (targetPinned.Add(path))
            {
                targetChanged = true;
            }
        }

        if (targetChanged)
        {
            SetPinnedPaths(target, targetPinned);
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
            bool siblingChanged = false;
            foreach (string path in normalizedIncoming)
            {
                if (siblingPinned.Remove(path))
                {
                    siblingChanged = true;
                }
            }

            if (siblingChanged)
            {
                SetPinnedPaths(sibling, siblingPinned);
                modified.Add(sibling);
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
        Action onClearPinned)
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
