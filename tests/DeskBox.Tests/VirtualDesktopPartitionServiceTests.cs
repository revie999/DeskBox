using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class VirtualDesktopPartitionServiceTests
{
    [Fact]
    public void FilterItemsForWidget_SplitsDesktopByCategoryAndCatchesUncoveredInOther()
    {
        var (desktopPath, _) = FileService.GetDesktopPaths();
        var foldersWidget = new WidgetConfig
        {
            Id = "w-folders",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = desktopPath
        };
        VirtualDesktopPartitionService.SetBucket(foldersWidget, VirtualDesktopPartitionService.BucketFolders);

        var docsWidget = new WidgetConfig
        {
            Id = "w-docs",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = desktopPath
        };
        VirtualDesktopPartitionService.SetBucket(docsWidget, VirtualDesktopPartitionService.BucketDocuments);

        var otherWidget = new WidgetConfig
        {
            Id = "w-other",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = desktopPath
        };
        VirtualDesktopPartitionService.SetBucket(otherWidget, VirtualDesktopPartitionService.BucketOther);

        WidgetConfig[] allWidgets = [foldersWidget, docsWidget, otherWidget];
        WidgetItem[] items =
        [
            new() { Name = "Projects", Path = Path.Combine(desktopPath, "Projects"), IsFolder = true },
            new() { Name = "Plan.docx", Path = Path.Combine(desktopPath, "Plan.docx"), IsFolder = false },
            new() { Name = "Photo.png", Path = Path.Combine(desktopPath, "Photo.png"), IsFolder = false }
        ];

        IReadOnlyList<WidgetItem> folderItems =
            VirtualDesktopPartitionService.FilterItemsForWidget(foldersWidget, allWidgets, items);
        IReadOnlyList<WidgetItem> docItems =
            VirtualDesktopPartitionService.FilterItemsForWidget(docsWidget, allWidgets, items);
        IReadOnlyList<WidgetItem> otherItems =
            VirtualDesktopPartitionService.FilterItemsForWidget(otherWidget, allWidgets, items);

        Assert.Single(folderItems);
        Assert.Equal("Projects", folderItems[0].Name);

        Assert.Single(docItems);
        Assert.Equal("Plan.docx", docItems[0].Name);

        // No active Images virtual widget -> Photo.png falls back into Other so nothing is hidden.
        Assert.Single(otherItems);
        Assert.Equal("Photo.png", otherItems[0].Name);
    }

    [Fact]
    public void AssignPathsToVirtualWidget_MovesItemVirtuallyBetweenBoxesWithoutDuplicates()
    {
        var (desktopPath, _) = FileService.GetDesktopPaths();
        var docsWidget = new WidgetConfig
        {
            Id = "w-docs",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = desktopPath
        };
        VirtualDesktopPartitionService.SetBucket(docsWidget, VirtualDesktopPartitionService.BucketDocuments);

        var customWidget = new WidgetConfig
        {
            Id = "w-custom",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = desktopPath
        };
        VirtualDesktopPartitionService.SetBucket(customWidget, VirtualDesktopPartitionService.BucketCustom);

        string docPath = Path.Combine(desktopPath, "Spec.pdf");
        WidgetConfig[] allWidgets = [docsWidget, customWidget];
        WidgetItem[] items = [new() { Name = "Spec.pdf", Path = docPath, IsFolder = false }];

        VirtualDesktopPartitionService.AssignPathsToVirtualWidget(customWidget, allWidgets, [docPath]);

        Assert.Empty(VirtualDesktopPartitionService.FilterItemsForWidget(docsWidget, allWidgets, items));
        IReadOnlyList<WidgetItem> customItems =
            VirtualDesktopPartitionService.FilterItemsForWidget(customWidget, allWidgets, items);
        Assert.Single(customItems);
        Assert.Equal("Spec.pdf", customItems[0].Name);

        // Dragging back to Documents reassigns cleanly without leaving stale pins in Custom.
        VirtualDesktopPartitionService.AssignPathsToVirtualWidget(docsWidget, allWidgets, [docPath]);
        Assert.Single(VirtualDesktopPartitionService.FilterItemsForWidget(docsWidget, allWidgets, items));
        Assert.Empty(VirtualDesktopPartitionService.FilterItemsForWidget(customWidget, allWidgets, items));
    }

    [Fact]
    public void IsFileWidgetPathConflict_AllowsMultipleVirtualDesktopWidgetsOnSameDesktop()
    {
        var (desktopPath, _) = FileService.GetDesktopPaths();
        var existingVirtual = new WidgetConfig
        {
            Id = "w-v1",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = desktopPath
        };
        VirtualDesktopPartitionService.SetBucket(existingVirtual, VirtualDesktopPartitionService.BucketShortcuts);

        bool conflict = WidgetManager.IsFileWidgetPathConflict(
            desktopPath,
            candidateFollowsDefaultStoragePath: false,
            existingVirtual);

        Assert.False(conflict);
    }

    [Fact]
    public void ReleasePathsToDesktop_ExcludesItemFromAllVirtualBoxesAndAllowsReassignBack()
    {
        var (desktopPath, _) = FileService.GetDesktopPaths();
        var docsWidget = new WidgetConfig
        {
            Id = "w-docs",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = desktopPath
        };
        VirtualDesktopPartitionService.SetBucket(docsWidget, VirtualDesktopPartitionService.BucketDocuments);

        var otherWidget = new WidgetConfig
        {
            Id = "w-other",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = desktopPath
        };
        VirtualDesktopPartitionService.SetBucket(otherWidget, VirtualDesktopPartitionService.BucketOther);

        string keepPath = Path.Combine(desktopPath, "KeepInBox.pdf");
        string releasePath = Path.Combine(desktopPath, "BackToDesktop.docx");
        WidgetConfig[] allWidgets = [docsWidget, otherWidget];
        WidgetItem[] items =
        [
            new() { Name = "KeepInBox.pdf", Path = keepPath, IsFolder = false },
            new() { Name = "BackToDesktop.docx", Path = releasePath, IsFolder = false }
        ];

        VirtualDesktopPartitionService.ReleasePathsToDesktop(allWidgets, [releasePath]);

        IReadOnlyList<WidgetItem> docsAfterRelease =
            VirtualDesktopPartitionService.FilterItemsForWidget(docsWidget, allWidgets, items);
        Assert.Single(docsAfterRelease);
        Assert.Equal("KeepInBox.pdf", docsAfterRelease[0].Name);

        Assert.Empty(VirtualDesktopPartitionService.FilterItemsForWidget(otherWidget, allWidgets, items));

        HashSet<string> virtualizedPaths =
            VirtualDesktopPartitionService.ComputeAllVirtualizedDesktopPaths(allWidgets, items);
        Assert.Contains(keepPath, virtualizedPaths);
        Assert.DoesNotContain(releasePath, virtualizedPaths);

        // Dragging the released desktop file back into any virtual box restores it to virtual management.
        VirtualDesktopPartitionService.AssignPathsToVirtualWidget(otherWidget, allWidgets, [releasePath]);
        IReadOnlyList<WidgetItem> otherAfterReassign =
            VirtualDesktopPartitionService.FilterItemsForWidget(otherWidget, allWidgets, items);
        Assert.Single(otherAfterReassign);
        Assert.Equal("BackToDesktop.docx", otherAfterReassign[0].Name);

        HashSet<string> virtualizedAfterReassign =
            VirtualDesktopPartitionService.ComputeAllVirtualizedDesktopPaths(allWidgets, items);
        Assert.Contains(releasePath, virtualizedAfterReassign);
    }

    [Fact]
    public void VirtualDesktopIconParkingInterop_ComputesSafeOffScreenAndClampedRestorePoints()
    {
        DesktopIconPoint park = VirtualDesktopIconParkingInterop.ComputeParkCoordinate(0, 0, 2560, 1440);
        Assert.True(VirtualDesktopIconParkingInterop.IsPointOffScreen(park, 0, 0, 2560, 1440));
        Assert.InRange(park.X, 10000, 30000);
        Assert.InRange(park.Y, 10000, 30000);

        DesktopIconPoint validOriginal = VirtualDesktopIconParkingInterop.ClampRestoreCoordinate(
            new DesktopIconPoint(420, 300),
            0,
            0,
            2560,
            1440);
        Assert.Equal(new DesktopIconPoint(420, 300), validOriginal);

        DesktopIconPoint staleOffScreen = VirtualDesktopIconParkingInterop.ClampRestoreCoordinate(
            new DesktopIconPoint(12560, 11440),
            0,
            0,
            2560,
            1440);
        Assert.False(VirtualDesktopIconParkingInterop.IsPointOffScreen(staleOffScreen, 0, 0, 2560, 1440));
        Assert.InRange(staleOffScreen.X, 24, 2464);
        Assert.InRange(staleOffScreen.Y, 24, 1344);
    }
}
