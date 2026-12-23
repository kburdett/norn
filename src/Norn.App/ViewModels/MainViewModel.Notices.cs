using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Norn.App.ViewModels;

/// <summary>Toasts, and the bell's list.</summary>
public sealed partial class MainViewModel
{
    // ---- Notifications (toasts, and the bell's list) ----

    /// <summary>How many toasts show at once; older ones leave the corner but stay behind the bell.</summary>
    private const int MaxToasts = 5;

    /// <summary>The toasts in the window's corner, oldest first (the newest is at the bottom).</summary>
    public ObservableCollection<NotificationViewModel> Toasts { get; } = [];

    /// <summary>Every notice this session, newest first (behind the bell in the status bar).</summary>
    public ObservableCollection<NotificationViewModel> Notifications { get; } = [];

    /// <summary>Notices since the bell's list was last opened.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread))]
    public partial int UnreadCount { get; set; }

    public bool HasUnread => UnreadCount > 0;

    public bool HasNotifications => Notifications.Count > 0;

    /// <summary>Shows a toast, and keeps the notice in the session's list.</summary>
    private void ShowStatus(NoticeSeverity severity, string title, string message)
    {
        NotificationViewModel notice = new(severity, title, message, _clock.GetLocalNow());
        Notifications.Insert(0, notice);
        UnreadCount++;
        OnPropertyChanged(nameof(HasNotifications));

        Toasts.Add(notice);
        while (Toasts.Count > MaxToasts) Toasts.RemoveAt(0);
        if (!notice.StaysUntilClosed) _ui.CreateTimer(() => DismissToast(notice)).Start(TimeSpan.FromSeconds(6));
    }

    public void DismissToast(NotificationViewModel notice) => Toasts.Remove(notice);

    /// <summary>The bell's list was opened: everything in it has been seen.</summary>
    public void MarkNotificationsRead() => UnreadCount = 0;

    public void ClearNotifications()
    {
        Notifications.Clear();
        Toasts.Clear();
        UnreadCount = 0;
        OnPropertyChanged(nameof(HasNotifications));
    }
}
