using Microsoft.Extensions.Logging;
using Norn.App.ViewModels;
using Norn.Sync;

namespace Norn.App.Services;

/// <summary>
/// Every message Norn logs, source-generated (no formatting cost when a level is off, and Native
/// AOT-safe). Messages identify things by ID, host and status, never by task content.
/// </summary>
internal static partial class LogMessages
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Norn {Version} starting")]
    public static partial void Starting(this ILogger logger, string? version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Norn closing")]
    public static partial void Closing(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Database created (schema {Version})")]
    public static partial void DatabaseCreated(this ILogger logger, int version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Database upgraded from schema {From} to {To}")]
    public static partial void DatabaseUpgraded(this ILogger logger, int from, int to);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{File} couldn't be read, so defaults are used: {Reason}")]
    public static partial void FileUnreadable(this ILogger logger, string file, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{File} couldn't be saved: {Reason}")]
    public static partial void FileNotSaved(this ILogger logger, string file, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The notification area icon couldn't be {Action}")]
    public static partial void TrayIconFailed(this ILogger logger, string action);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Starting at sign-in couldn't be turned {State}: {Reason}")]
    public static partial void StartupRegistrationFailed(this ILogger logger, string state, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Sync starting ({Trigger})")]
    public static partial void SyncStarting(this ILogger logger, SyncTrigger trigger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Offline: sync waits for the network")]
    public static partial void WaitingForNetwork(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Unhandled exception")]
    public static partial void Unhandled(this ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Added account {Account} ({Host})")]
    public static partial void AccountAdded(this ILogger logger, long account, string host);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed account {Account}")]
    public static partial void AccountRemoved(this ILogger logger, long account);

    [LoggerMessage(Level = LogLevel.Information, Message = "{What} list {List} of account {Account}")]
    public static partial void ListManaged(this ILogger logger, string what, long? list, long account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A password account {Account} no longer uses is still in Credential Manager")]
    public static partial void PasswordLeftBehind(this ILogger logger, long account, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} list(s) of account {Account} that are no longer on the server")]
    public static partial void ListsRemoved(this ILogger logger, long account, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notifications are unavailable, so reminders won't show: {Reason}")]
    public static partial void NotificationsUnavailable(this ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A notification couldn't be shown: 0x{HResult:X8} {Reason}")]
    public static partial void NotificationFailed(this ILogger logger, int hResult, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Showing {Count} reminder(s){Grouped}")]
    public static partial void ShowingReminders(this ILogger logger, int count, string grouped);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Updated account {Account} (user name changed: {UserNameChanged}, password changed: {PasswordChanged})")]
    public static partial void AccountUpdated(this ILogger logger, long account, bool userNameChanged, bool passwordChanged);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rebuilding account {Account} from the server")]
    public static partial void Rebuilding(this ILogger logger, long account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sync of account {Account} failed: {Error}")]
    public static partial void AccountSyncFailed(this ILogger logger, long account, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sync of account {Account} failed unexpectedly")]
    public static partial void AccountSyncFailedUnexpectedly(this ILogger logger, long account, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sync ({Trigger}) failed")]
    public static partial void SyncFailed(this ILogger logger, SyncTrigger trigger, Exception exception);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Norn couldn't start")]
    public static partial void StartupFailed(this ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sync of list {List} failed: {Error}")]
    public static partial void ListSyncFailed(this ILogger logger, long list, string? error);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Synced {Accounts} account(s): {Changes} change(s), {Conflicts} conflict(s), {KeptAside} kept aside, {Errors} error(s)")]
    public static partial void Synced(this ILogger logger, int accounts, int changes, int conflicts, int keptAside, int errors);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An edit to item {Item} failed: {Error}")]
    public static partial void EditFailed(this ILogger logger, long item, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A sync was still running when Norn closed")]
    public static partial void SyncOutlivedShutdown(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "An edit to item {Item} failed unexpectedly")]
    public static partial void EditFailedUnexpectedly(this ILogger logger, long item, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Checked for updates to {Current}; newer version: {Found}")]
    public static partial void UpdateChecked(this ILogger logger, Version current, Version? found);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update {Version} downloaded; starting its installer")]
    public static partial void UpdateInstalling(this ILogger logger, Version version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update: {Stage}: {Reason} ({Cause})")]
    public static partial void UpdateFailed(this ILogger logger, UpdateStage stage, string reason, string cause);
}
