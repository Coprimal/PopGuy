// Linux shims: the file and folder pickers, over the xdg-desktop-portal FileChooser (the portal runs the desktop's own
// dialog). A cancelled or failed dialog (or no portal) returns null, which every caller already handles.
using PopGuy.Platform.Interop;
using Windows.Foundation;
using Windows.Storage;

namespace PopGuy.Shims
{
    /// <summary>What the three pickers share: the portal call and the Windows-shaped filters and results.</summary>
    internal static class PortalPickers
    {
        /// <summary>One filter for a Windows type list (".json", "*"): null when it holds "*" or nothing (any file).</summary>
        public static IReadOnlyList<(string Name, string[] Globs)> OneFilter(IEnumerable<string> types)
        {
            var globs = new List<string>();
            foreach (var type in types)
            {
                if (type is "*" or "*.*") return [];
                var t = type.TrimStart('*').TrimStart('.');
                if (t.Length > 0 && t.IndexOfAny(['/', '*', '?']) < 0) globs.Add("*." + t);
            }
            return globs.Count == 0 ? [] : [("Files", [.. globs])];
        }

        public static async Task<string[]?> ChooseAsync(bool save, bool multiple, bool directory, string? accept, string? name,
            IReadOnlyList<(string, string[])> filters, CancellationToken ct) =>
            !OperatingSystem.IsLinux()
                ? null
                : await Portal.ChooseFilesAsync(save, save ? "Save" : directory ? "Select folder" : "Open", multiple, directory,
                    accept, name, filters, ct).ConfigureAwait(false);

        public static async Task<StorageFile?> FileAsync(string path) =>
            await StorageFile.GetFileFromPathAsync(path).AsTask().ConfigureAwait(false);
    }
}

namespace Windows.Storage.Pickers
{
    internal sealed class FileOpenPicker
    {
        public PickerLocationId SuggestedStartLocation { get; set; }

        public PickerViewMode ViewMode { get; set; }

        public string? CommitButtonText { get; set; }

        public IList<string> FileTypeFilter { get; } = [];

        public IAsyncOperation<StorageFile?> PickSingleFileAsync() => Task.Run(async () =>
        {
            var paths = await PopGuy.Shims.PortalPickers.ChooseAsync(false, false, false, CommitButtonText, null,
                PopGuy.Shims.PortalPickers.OneFilter(FileTypeFilter), CancellationToken.None).ConfigureAwait(false);
            return paths is null ? null : await PopGuy.Shims.PortalPickers.FileAsync(paths[0]).ConfigureAwait(false);
        }).AsAsyncOperation();

        public IAsyncOperation<IReadOnlyList<StorageFile>> PickMultipleFilesAsync() => Task.Run(async () =>
        {
            var paths = await PopGuy.Shims.PortalPickers.ChooseAsync(false, true, false, CommitButtonText, null,
                PopGuy.Shims.PortalPickers.OneFilter(FileTypeFilter), CancellationToken.None).ConfigureAwait(false);
            var files = new List<StorageFile>();
            foreach (var path in paths ?? [])
                files.Add(await PopGuy.Shims.PortalPickers.FileAsync(path).ConfigureAwait(false));
            return (IReadOnlyList<StorageFile>)files;
        }).AsAsyncOperation();
    }

    internal sealed class FileSavePicker
    {
        public PickerLocationId SuggestedStartLocation { get; set; }

        public string? SuggestedFileName { get; set; }

        public string? DefaultFileExtension { get; set; }

        public string? CommitButtonText { get; set; }

        public IDictionary<string, IList<string>> FileTypeChoices { get; } = new Dictionary<string, IList<string>>();

        public IAsyncOperation<StorageFile?> PickSaveFileAsync() => Task.Run(async () =>
        {
            var name = SuggestedFileName;
            // As WinRT: without a default extension, the first file type's first extension names the file.
            var extension = !string.IsNullOrEmpty(DefaultFileExtension)
                ? DefaultFileExtension
                : FileTypeChoices.Values.FirstOrDefault()?.FirstOrDefault();
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(extension) && Path.GetExtension(name).Length == 0)
                name += extension;
            var filters = FileTypeChoices.Select(c => (c.Key, PopGuy.Shims.PortalPickers.OneFilter(c.Value) is [var f] ? f.Globs : []))
                .Where(c => c.Item2.Length > 0).ToList();
            var paths = await PopGuy.Shims.PortalPickers.ChooseAsync(true, false, false, CommitButtonText, name, filters,
                CancellationToken.None).ConfigureAwait(false);
            if (paths is null) return null;
            // As on Windows, the picked file exists (empty) once chosen: the portal only names it.
            if (!File.Exists(paths[0])) File.Create(paths[0]).Dispose();
            return await PopGuy.Shims.PortalPickers.FileAsync(paths[0]).ConfigureAwait(false);
        }).AsAsyncOperation();
    }

    internal sealed class FolderPicker
    {
        public PickerLocationId SuggestedStartLocation { get; set; }

        public string? CommitButtonText { get; set; }

        public IList<string> FileTypeFilter { get; } = [];

        public IAsyncOperation<StorageFolder?> PickSingleFolderAsync() => Task.Run(async () =>
        {
            var paths = await PopGuy.Shims.PortalPickers.ChooseAsync(false, false, true, CommitButtonText, null, [],
                CancellationToken.None).ConfigureAwait(false);
            return paths is null ? null : await StorageFolder.GetFolderFromPathAsync(paths[0]).AsTask().ConfigureAwait(false);
        }).AsAsyncOperation();
    }
}

namespace WinRT.Interop
{
    /// <summary>The Windows owner-window hand-over for a picker: nothing to hand over on Linux (the portal dialog takes no parent).</summary>
    internal static class InitializeWithWindow
    {
        public static void Initialize(object target, nint hwnd)
        {
        }
    }
}
