// Linux shims: the file and folder pickers. Uno's desktop pickers are not what the portal-based ones will be, so the head
// owns the seam: LINUX-STUB: 14.3 (the xdg-desktop-portal FileChooser replaces these bodies). Until then a picker shows
// nothing and reports "cancelled" (null), which every caller already handles.
using Windows.Foundation;
using Windows.Storage;

namespace Windows.Storage.Pickers
{
    /// <summary>LINUX-STUB: 14.3.</summary>
    internal sealed class FileOpenPicker
    {
        public PickerLocationId SuggestedStartLocation { get; set; }

        public PickerViewMode ViewMode { get; set; }

        public string? CommitButtonText { get; set; }

        public IList<string> FileTypeFilter { get; } = [];

        public IAsyncOperation<StorageFile?> PickSingleFileAsync() => Task.FromResult<StorageFile?>(null).AsAsyncOperation();

        public IAsyncOperation<IReadOnlyList<StorageFile>> PickMultipleFilesAsync() =>
            Task.FromResult<IReadOnlyList<StorageFile>>([]).AsAsyncOperation();
    }

    /// <summary>LINUX-STUB: 14.3.</summary>
    internal sealed class FileSavePicker
    {
        public PickerLocationId SuggestedStartLocation { get; set; }

        public string? SuggestedFileName { get; set; }

        public string? DefaultFileExtension { get; set; }

        public string? CommitButtonText { get; set; }

        public IDictionary<string, IList<string>> FileTypeChoices { get; } = new Dictionary<string, IList<string>>();

        public IAsyncOperation<StorageFile?> PickSaveFileAsync() => Task.FromResult<StorageFile?>(null).AsAsyncOperation();
    }

    /// <summary>LINUX-STUB: 14.3.</summary>
    internal sealed class FolderPicker
    {
        public PickerLocationId SuggestedStartLocation { get; set; }

        public string? CommitButtonText { get; set; }

        public IList<string> FileTypeFilter { get; } = [];

        public IAsyncOperation<StorageFolder?> PickSingleFolderAsync() => Task.FromResult<StorageFolder?>(null).AsAsyncOperation();
    }
}

namespace WinRT.Interop
{
    /// <summary>The Windows owner-window hand-over for a picker: nothing to hand over on Linux (the portal takes the parent later, 14.3).</summary>
    internal static class InitializeWithWindow
    {
        public static void Initialize(object target, nint hwnd)
        {
        }
    }
}
