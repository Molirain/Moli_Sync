using Avalonia.Controls;

namespace MoliSync.Client.Views;

public static class UploadDialog
{
    public static async Task<UploadMode?> ChooseModeAsync(
        Window? owner,
        int fileCount,
        long totalBytes,
        bool cloudAllowed)
    {
        var window = new UploadChoiceWindow(fileCount, totalBytes, cloudAllowed);
        return owner is null ? null : await window.ShowDialog<UploadMode?>(owner);
    }

    /// <summary>
    /// Runs an upload or P2P transfer inside a progress dialog. Returns true
    /// when the transfer completed, or false when the user canceled it.
    /// </summary>
    public static async Task<bool> RunAsync(
        Window? owner,
        string title,
        Func<IProgress<UploadProgress>, CancellationToken, Task> action)
    {
        if (owner is null)
        {
            return false;
        }

        var window = new UploadProgressWindow(title, action);
        await window.ShowDialog(owner);
        window.ThrowIfFailed();
        return !window.WasCanceled;
    }
}
