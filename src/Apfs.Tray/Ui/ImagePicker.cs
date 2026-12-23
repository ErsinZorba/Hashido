using System.Windows;
using Apfs.Windows.Tray;
using Microsoft.Win32;

namespace Apfs.Tray.Ui;

/// <summary>Disk görüntüsü seçtiren Windows pencereleri (1.9.8). Paket görüntüsü (.sparsebundle) Windows'ta klasördür: içine girilirse <c>Info.plist</c>'i seçilir.</summary>
internal static class ImagePicker
{
    public static Task OpenFilesAsync(AppController app, Window? owner)
    {
        var dialog = new OpenFileDialog
        {
            Multiselect = true, CheckFileExists = true,
            Filter = $"{WinText.U("Image.FileType")}|*.dmg;*.sparseimage;*.cdr;*.img;Info.plist|{WinText.U("Image.AllFiles")}|*.*",
        };
        return OpenAsync(app, owner, dialog, () => dialog.FileNames);
    }

    public static Task OpenFoldersAsync(AppController app, Window? owner)
    {
        var dialog = new OpenFolderDialog { Multiselect = true };
        return OpenAsync(app, owner, dialog, () => dialog.FolderNames);
    }

    private static async Task OpenAsync(AppController app, Window? owner, CommonDialog dialog, Func<string[]> chosen)
    {
        if (AppController.Modal(() => owner is { IsVisible: true } ? dialog.ShowDialog(owner) : dialog.ShowDialog()) != true) return;
        foreach (string path in chosen()) await app.OpenImageAsync(path, owner);
    }
}
