namespace Norn.App.Services;

/// <summary>
/// Saves one of Norn's small JSON files without making the caller wait for the disk. Saves are
/// written one after another in the order asked for, so the file ends up with the latest. Used
/// from the UI thread, like what it saves; a failure is only logged (<see cref="JsonFile.Save"/>).
/// </summary>
internal sealed class JsonFileSaver(string path, string logCategory)
{
    private Task _saving = Task.CompletedTask;

    public Task SaveAsync(string json) =>
        _saving = _saving.ContinueWith(_ => JsonFile.Save(path, json, AppLog.For(logCategory)),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    /// <summary>When every save asked for so far has been written.</summary>
    public Task WhenSavedAsync() => _saving;
}
