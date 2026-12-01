using Windows.Storage.Pickers;

namespace CortEX.Views.Settings;

/// File / folder pickers bound to the main window (unpackaged: InitializeWithWindow). Paths or null.
internal static class FilePickers
{
    private static void Bind(object picker)
    {
        if (App.Window is { } w) WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(w));
    }

    public static async Task<string?> PickFolder()
    {
        var p = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        p.FileTypeFilter.Add("*");
        Bind(p);
        return (await p.PickSingleFolderAsync())?.Path;
    }

    public static async Task<string?> PickOpen(params string[] extensions)
    {
        var p = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        foreach (var e in extensions) p.FileTypeFilter.Add(e);
        Bind(p);
        return (await p.PickSingleFileAsync())?.Path;
    }

    public static async Task<string?> PickSave(string suggestedName, string typeName, params string[] extensions)
    {
        var p = new FileSavePicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = suggestedName };
        p.FileTypeChoices.Add(typeName, extensions.ToList());
        Bind(p);
        return (await p.PickSaveFileAsync())?.Path;
    }
}
