using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace IptvPlayer;

public partial class MainWindow
{
    private readonly DispatcherTimer playbackTimers = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<Guid, StreamRecording> scheduledRecordings = [];
    private readonly Dictionary<Guid, Window> switchWarnings = [];
    private readonly HashSet<Guid> notifiedSwitches = [];
    private readonly HashSet<Guid> timerDispatches = [];
    private DateTimeOffset? sleepAt;
    private Window? sleepWarning;
    private TextBlock? sleepWarningCountdown;
    private Window? playbackTimersWindow;
    private ListBox? timerList;
    private TextBlock? sleepStatus;
    private TextBlock? emptyTimerList;
    private StackPanel? timerEntries;
    private Button? cancelSleepButton;

    private void ProgrammeTimer_Click(object sender, RoutedEventArgs e)
    {
        if (Channels.SelectedItem is not Channel channel || Guide.SelectedItem is not Programme programme ||
            settings.ActivePlaylistId is not { } playlistId || !channels.Contains(channel))
        {
            Status.Text = Ui.Text("Выберите канал и передачу в программе.");
            return;
        }
        var now = DateTimeOffset.UtcNow;
        if (IsParentalBlocked(channel))
        {
            Status.Text = Ui.Text("Таймер недоступен для защищённого канала.");
            return;
        }
        if (programme.Stop <= now)
        {
            Status.Text = Ui.Text("Эта передача уже закончилась.");
            return;
        }
        var target = new RecentView(playlistId, ArchiveStreamKey(channel), channel.Name, channel.Group, channel.TvgId,
            programme.Start, programme.Stop, programme.Title);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = $"{programme.Title}\n{channel.Name} · {programme.TimeRange}", TextWrapping = TextWrapping.Wrap });
        var record = new Button { Content = Ui.Text("Записать"), Margin = new Thickness(0, 12, 0, 0) };
        var tune = new Button { Content = Ui.Text("Переключить канал в начале передачи"), Margin = new Thickness(0, 8, 0, 0),
            IsEnabled = programme.Start > now };
        panel.Children.Add(record);
        panel.Children.Add(tune);
        var dialog = CreateTimerWindow(Ui.Text("Таймер передачи"), panel, 420);
        record.Click += (_, _) =>
        {
            var folder = new OpenFolderDialog { Title = Ui.Text("Папка для записи передачи") };
            if (folder.ShowDialog(dialog) != true) return;
            var safe = string.Concat(programme.Title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            if (safe.Length > 80) safe = safe[..80];
            var id = Guid.NewGuid();
            var destination = Path.Combine(folder.FolderName, $"{safe} {programme.Start.ToLocalTime():yyyy-MM-dd HH-mm} {id.ToString()[..8]}.ts");
            if (AddProgrammeTimer(new ProgrammeTimer(id, target, destination))) dialog.Close();
        };
        tune.Click += (_, _) =>
        {
            if (AddProgrammeTimer(new ProgrammeTimer(Guid.NewGuid(), target, null))) dialog.Close();
        };
        dialog.ShowDialog();
    }

    private bool AddProgrammeTimer(ProgrammeTimer timer)
    {
        var now = DateTimeOffset.UtcNow;
        if (timer.Programme.Stop <= now || (!timer.IsRecording && timer.Programme.Start <= now))
        {
            Status.Text = Ui.Text("Время для этого таймера уже прошло.");
            return false;
        }
        var duplicate = settings.ProgrammeTimers.Any(item => item.IsRecording == timer.IsRecording &&
            item.Programme.Start == timer.Programme.Start && (!timer.IsRecording || item.Programme.StreamKey == timer.Programme.StreamKey));
        if (duplicate)
        {
            Status.Text = timer.IsRecording ? Ui.Text("Запись этой передачи уже запланирована.") : Ui.Text("На это время уже назначено переключение.");
            return false;
        }
        settings.ProgrammeTimers.Add(timer);
        SaveSettings();
        Status.Text = Ui.Format($"Таймер назначен: {timer.Programme.Title}.");
        RefreshTimerList();
        return true;
    }

    private void CheckPlaybackTimers()
    {
        if (closed || restoring) return;
        var now = DateTimeOffset.UtcNow;
        if (sleepAt is { } shutdown && now >= shutdown)
        {
            SetSleepDeadline(null);
            Close();
            return;
        }
        if (sleepAt is { } deadline && deadline - now <= TimeSpan.FromMinutes(1))
        {
            if (sleepWarning is null)
            {
                var warning = CreateSleepWarning(playbackTimersWindow ?? this);
                UpdateSleepCountdown(deadline - now);
                warning.Show();
            }
            else UpdateSleepCountdown(deadline - now);
        }
        foreach (var timer in settings.ProgrammeTimers.ToArray())
        {
            if (timer.Programme.Start is not { } start || timer.Programme.Stop is not { } stop || stop <= now)
            {
                FinishProgrammeTimer(timer, scheduledRecordings.ContainsKey(timer.Id) ? "" : Ui.Text("Время таймера прошло."));
                continue;
            }
            if (start <= now)
            {
                if (!timer.IsRecording && !notifiedSwitches.Contains(timer.Id))
                {
                    FinishProgrammeTimer(timer, Ui.Text("Время переключения пропущено."));
                    continue;
                }
                DismissSwitchWarning(timer.Id);
                if (!scheduledRecordings.ContainsKey(timer.Id) && timerDispatches.Add(timer.Id)) _ = RunProgrammeTimer(timer);
            }
            else if (!timer.IsRecording && start - now <= TimeSpan.FromMinutes(2) && notifiedSwitches.Add(timer.Id))
                ShowSwitchWarning(timer);
        }
    }

    private async Task RunProgrammeTimer(ProgrammeTimer timer)
    {
        try
        {
            var resolved = await ResolveSavedChannel(timer.Programme, lifetime.Token);
            if (closed || !settings.ProgrammeTimers.Contains(timer)) return;
            if (timer.Programme.Stop <= DateTimeOffset.UtcNow)
            {
                FinishProgrammeTimer(timer, Ui.Text("Время таймера прошло."));
                return;
            }
            if (resolved is not { } item)
            {
                FinishProgrammeTimer(timer, Ui.Text("Канал для таймера больше не найден."));
                return;
            }
            if (IsParentalBlocked(item.Channel))
            {
                FinishProgrammeTimer(timer, Ui.Text("Таймер недоступен для защищённого канала."));
                return;
            }
            if (timer.RecordingPath is { } path)
            {
                if (vlc is null) throw new InvalidOperationException();
                var recording = new StreamRecording(vlc, item.Channel.Stream, path);
                scheduledRecordings.Add(timer.Id, recording);
                recording.Finished += (finished, failed) => _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!closed && scheduledRecordings.TryGetValue(timer.Id, out var active) && ReferenceEquals(active, finished))
                        FinishProgrammeTimer(timer, failed ? Ui.Text("Поток записи прервался.") : Ui.Text("Поток записи завершился."));
                });
                Status.Text = Ui.Format($"Началась запись по таймеру: {timer.Programme.Title}.");
                RefreshTimerList();
                return;
            }
            var ok = await ActivateSavedChannel(item.Playlist, item.Data, item.Channel) && PlayChannel(item.Channel, allowPinPrompt: false);
            FinishProgrammeTimer(timer, ok ? Ui.Format($"Переключено по таймеру: {item.Channel.Name}.") : Ui.Text("Не удалось переключить канал."));
        }
        catch
        {
            if (!closed && settings.ProgrammeTimers.Contains(timer))
                FinishProgrammeTimer(timer, timer.IsRecording ? Ui.Text("Не удалось начать запись по таймеру.") : Ui.Text("Не удалось переключить канал."));
        }
        finally { timerDispatches.Remove(timer.Id); }
    }

    private void ShowSwitchWarning(ProgrammeTimer timer)
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = Ui.Format($"В {timer.Programme.Start?.ToLocalTime():HH:mm} плеер переключится на «{timer.Programme.ChannelName}».") +
                Ui.Format($"\n{timer.Programme.Title}\n\nБез отмены переключение произойдёт по расписанию."),
            TextWrapping = TextWrapping.Wrap
        });
        var confirm = new Button { Content = Ui.Text("Подтвердить"), Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = Ui.Text("Отменить переключение"), Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(confirm);
        panel.Children.Add(cancel);
        var warning = CreateTimerWindow(Ui.Text("Переключение по таймеру"), panel, 410);
        warning.ShowActivated = false;
        warning.Topmost = true;
        switchWarnings.Add(timer.Id, warning);
        confirm.Click += (_, _) => DismissSwitchWarning(timer.Id);
        cancel.Click += (_, _) => FinishProgrammeTimer(timer, Ui.Text("Переключение отменено."));
        warning.Closed += (_, _) => switchWarnings.Remove(timer.Id);
        warning.Show();
    }

    private void DismissSwitchWarning(Guid id)
    {
        if (switchWarnings.Remove(id, out var warning)) warning.Close();
    }

    private void FinishProgrammeTimer(ProgrammeTimer timer, string message)
    {
        DismissSwitchWarning(timer.Id);
        notifiedSwitches.Remove(timer.Id);
        settings.ProgrammeTimers.Remove(timer);
        if (scheduledRecordings.Remove(timer.Id, out var recording))
        {
            try
            {
                message += recording.Stop() > 0 ? Ui.Format($" Запись сохранена: {recording.Destination}") : Ui.Text(" Запись не получена.");
            }
            catch { message += Ui.Format($" Полученная часть записи: {recording.PartialPath}"); }
        }
        if (!string.IsNullOrWhiteSpace(message)) Status.Text = message.Trim();
        SaveSettings();
        RefreshTimerList();
    }

    private void ClosePlaybackTimers()
    {
        playbackTimers.Stop();
        DismissSleepWarning();
        foreach (var id in switchWarnings.Keys.ToArray()) DismissSwitchWarning(id);
        foreach (var timer in settings.ProgrammeTimers.Where(timer => scheduledRecordings.ContainsKey(timer.Id)).ToArray())
            FinishProgrammeTimer(timer, "");
    }

    private void SetSleepDeadline(DateTimeOffset? deadline)
    {
        sleepAt = deadline;
        DismissSleepWarning();
        RefreshTimerList();
    }

    private void DismissSleepWarning()
    {
        var warning = sleepWarning;
        sleepWarning = null;
        sleepWarningCountdown = null;
        warning?.Close();
    }

    private void UpdateSleepCountdown(TimeSpan remaining)
    {
        if (sleepWarningCountdown is null) return;
        var seconds = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
        sleepWarningCountdown.Text = $"{seconds / 60:00}:{seconds % 60:00}";
    }

    private Window CreateSleepWarning(Window owner)
    {
        var accent = (Brush)FindResource("Accent");
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = Ui.Text("Плеер закроется через"), TextWrapping = TextWrapping.Wrap,
            FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center
        });
        sleepWarningCountdown = new TextBlock
        {
            FontSize = 38, FontWeight = FontWeights.SemiBold, Foreground = accent,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 14)
        };
        System.Windows.Automation.AutomationProperties.SetName(sleepWarningCountdown, Ui.Text("Осталось до выключения"));
        panel.Children.Add(sleepWarningCountdown);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var confirm = new Button { Content = Ui.Text("Подтвердить"), Background = accent, Foreground = Background };
        var cancel = new Button { Content = Ui.Text("Отменить выключение"), Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        var warning = CreateTimerWindow(Ui.Text("Выключение по таймеру"), panel, 385, owner);
        warning.Topmost = true;
        warning.ShowActivated = false;
        sleepWarning = warning;
        confirm.Click += (_, _) =>
        {
            confirm.Content = Ui.Text("Подтверждено");
            confirm.IsEnabled = false;
        };
        cancel.Click += (_, _) => SetSleepDeadline(null);
        warning.Closed += (_, _) =>
        {
            if (!ReferenceEquals(sleepWarning, warning)) return;
            sleepWarning = null;
            sleepWarningCountdown = null;
            sleepAt = null;
            RefreshTimerList();
        };
        return warning;
    }

    private void PlaybackTimers_Click(object sender, RoutedEventArgs e) => CreatePlaybackTimersWindow(this).ShowDialog();

    private Window CreatePlaybackTimersWindow(Window owner)
    {
        var muted = new SolidColorBrush(Color.FromRgb(166, 174, 186));
        var surface = new SolidColorBrush(Color.FromRgb(29, 34, 42));
        var border = new SolidColorBrush(Color.FromRgb(56, 64, 77));
        var accent = (Brush)FindResource("Accent");
        TextBlock Heading(string text) => new() { Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold };
        Border Card(Panel content) => new()
        {
            Background = surface, BorderBrush = border, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(16), Child = content
        };
        timerList = new ListBox { MaxHeight = 250, Margin = new Thickness(0, 8, 0, 0) };
        emptyTimerList = new TextBlock
        {
            Text = Ui.Text("Нет запланированных записей и переключений."),
            Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
        };
        sleepStatus = new TextBlock { Margin = new Thickness(0, 6, 0, 12), TextWrapping = TextWrapping.Wrap };
        var minutes = new TextBox
        {
            Text = "30", Width = 60, Background = Background, Foreground = Foreground, CaretBrush = accent,
            BorderBrush = border, BorderThickness = new Thickness(1), Padding = new Thickness(8, 5, 8, 5),
            VerticalContentAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(minutes, Ui.Text("Минуты до выключения"));
        var startSleep = new Button
        {
            Content = Ui.Text("Установить таймер"), Background = accent, Foreground = Background, Margin = new Thickness(12, 0, 0, 0)
        };
        var cancelSleep = new Button { Content = Ui.Text("Отменить"), Margin = new Thickness(8, 0, 0, 0) };
        cancelSleepButton = cancelSleep;
        var sleepActions = new StackPanel { Orientation = Orientation.Horizontal };
        sleepActions.Children.Add(minutes);
        sleepActions.Children.Add(new TextBlock { Text = Ui.Text("мин"), Foreground = muted, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0) });
        sleepActions.Children.Add(startSleep);
        sleepActions.Children.Add(cancelSleep);
        var remove = new Button { Content = Ui.Text("Отменить выбранный таймер"), IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        timerEntries = new StackPanel();
        timerEntries.Children.Add(timerList);
        timerEntries.Children.Add(remove);
        var scheduled = new StackPanel();
        scheduled.Children.Add(Heading(Ui.Text("Записи и переключения")));
        scheduled.Children.Add(emptyTimerList);
        scheduled.Children.Add(timerEntries);
        var sleep = new StackPanel();
        sleep.Children.Add(Heading(Ui.Text("Выключение плеера")));
        sleep.Children.Add(sleepStatus);
        sleep.Children.Add(sleepActions);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Card(scheduled));
        var sleepCard = Card(sleep);
        sleepCard.Margin = new Thickness(0, 12, 0, 0);
        panel.Children.Add(sleepCard);
        var dialog = CreateTimerWindow(Ui.Text("Таймеры"), panel, 470, owner);
        playbackTimersWindow = dialog;
        timerList.SelectionChanged += (_, _) => remove.IsEnabled = timerList?.SelectedItem is ListBoxItem;
        remove.Click += (_, _) =>
        {
            if ((timerList?.SelectedItem as ListBoxItem)?.Tag is ProgrammeTimer timer)
                FinishProgrammeTimer(timer, Ui.Text("Таймер отменён."));
        };
        startSleep.Click += (_, _) =>
        {
            if (!int.TryParse(minutes.Text, out var value) || value is < 1 or > 1440)
            {
                sleepStatus.Text = Ui.Text("Укажите от 1 до 1440 минут.");
                return;
            }
            SetSleepDeadline(DateTimeOffset.UtcNow.AddMinutes(value));
        };
        cancelSleep.Click += (_, _) => SetSleepDeadline(null);
        RefreshTimerList();
        dialog.Closing += (_, _) =>
        {
            if (sleepWarning?.Owner == dialog) DismissSleepWarning();
        };
        dialog.Closed += (_, _) =>
        {
            timerList = null;
            sleepStatus = null;
            emptyTimerList = null;
            timerEntries = null;
            cancelSleepButton = null;
            playbackTimersWindow = null;
        };
        return dialog;
    }

    private void RefreshTimerList()
    {
        if (timerList is null || sleepStatus is null || timerEntries is null ||
            emptyTimerList is null || cancelSleepButton is null) return;
        timerList.Items.Clear();
        foreach (var timer in settings.ProgrammeTimers.OrderBy(timer => timer.Programme.Start))
        {
            var label = timer.IsRecording
                ? (scheduledRecordings.ContainsKey(timer.Id) ? Ui.Text("Идёт запись") : Ui.Text("Запись")) : Ui.Text("Переключение");
            timerList.Items.Add(new ListBoxItem
            {
                Tag = timer,
                Content = new TextBlock { Text = $"{label} · {timer.Programme.Start?.ToLocalTime():dd.MM HH:mm}\n" +
                    $"{timer.Programme.Title} · {timer.Programme.ChannelName}", TextWrapping = TextWrapping.Wrap }
            });
        }
        var hasJobs = timerList.Items.Count > 0;
        timerEntries.Visibility = hasJobs ? Visibility.Visible : Visibility.Collapsed;
        emptyTimerList.Visibility = hasJobs ? Visibility.Collapsed : Visibility.Visible;
        cancelSleepButton.Visibility = sleepAt.HasValue ? Visibility.Visible : Visibility.Collapsed;
        sleepStatus.Foreground = sleepAt.HasValue ? (Brush)FindResource("Accent") : new SolidColorBrush(Color.FromRgb(166, 174, 186));
        sleepStatus.Text = sleepAt is { } when ? Ui.Format($"Плеер закроется в {when.ToLocalTime():dd.MM HH:mm}.") : Ui.Text("Таймер не установлен.");
    }

    private Window CreateTimerWindow(string title, Panel content, double width, Window? owner = null) => new()
    {
        Title = title, Owner = owner ?? this, Width = width, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Background, Foreground = Foreground,
        Resources = Resources, Content = content, ShowInTaskbar = false
    };
}
