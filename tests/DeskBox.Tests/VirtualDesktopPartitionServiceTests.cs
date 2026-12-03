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
    public void FreeDesktopBucket_HoldsOnlyAssignedItemsAndExcludesThemFromCategoryBoxes()
    {
        var (desktopPath, _) = FileService.GetDesktopPaths();
        var freeDesktopWidget = new WidgetConfig
        {
            Id = "w-free",
            WidgetKind = WidgetKind.File,
            MappedFolderPath = desktopPath
        };
        VirtualDesktopPartitionService.SetBucket(freeDesktopWidget, VirtualDesktopPartitionService.BucketFreeDesktop);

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

        Assert.True(VirtualDesktopPartitionService.IsFreeDesktopWidget(freeDesktopWidget));
        Assert.False(VirtualDesktopPartitionService.IsFreeDesktopWidget(docsWidget));

        string keepPath = Path.Combine(desktopPath, "KeepInBox.pdf");
        string freePath = Path.Combine(desktopPath, "OnFreeDesktop.docx");
        WidgetConfig[] allWidgets = [freeDesktopWidget, docsWidget, otherWidget];
        WidgetItem[] items =
        [
            new() { Name = "KeepInBox.pdf", Path = keepPath, IsFolder = false },
            new() { Name = "OnFreeDesktop.docx", Path = freePath, IsFolder = false }
        ];

        // Initially Free Desktop contains no desktop files (only system icons at runtime).
        Assert.Empty(VirtualDesktopPartitionService.FilterItemsForWidget(freeDesktopWidget, allWidgets, items));
        Assert.Equal(2, VirtualDesktopPartitionService.FilterItemsForWidget(docsWidget, allWidgets, items).Count);

        // Moving an item to Free Desktop removes it from Documents without moving physical files.
        VirtualDesktopPartitionService.AssignPathsToVirtualWidget(freeDesktopWidget, allWidgets, [freePath]);

        IReadOnlyList<WidgetItem> docsAfterMove =
            VirtualDesktopPartitionService.FilterItemsForWidget(docsWidget, allWidgets, items);
        Assert.Single(docsAfterMove);
        Assert.Equal("KeepInBox.pdf", docsAfterMove[0].Name);

        IReadOnlyList<WidgetItem> freeAfterMove =
            VirtualDesktopPartitionService.FilterItemsForWidget(freeDesktopWidget, allWidgets, items);
        Assert.Single(freeAfterMove);
        Assert.Equal("OnFreeDesktop.docx", freeAfterMove[0].Name);

        Assert.Empty(VirtualDesktopPartitionService.FilterItemsForWidget(otherWidget, allWidgets, items));

        // Dragging it back from Free Desktop to Other reassigns cleanly.
        VirtualDesktopPartitionService.AssignPathsToVirtualWidget(otherWidget, allWidgets, [freePath]);
        Assert.Empty(VirtualDesktopPartitionService.FilterItemsForWidget(freeDesktopWidget, allWidgets, items));
        IReadOnlyList<WidgetItem> otherAfterReassign =
            VirtualDesktopPartitionService.FilterItemsForWidget(otherWidget, allWidgets, items);
        Assert.Single(otherAfterReassign);
        Assert.Equal("OnFreeDesktop.docx", otherAfterReassign[0].Name);
    }
}
