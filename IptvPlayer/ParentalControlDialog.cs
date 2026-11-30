using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace IptvPlayer;

public partial class MainWindow
{
    private Uri? authorizedProtectedStream;
    private bool parentalPinPromptOpen;
    private int pinFailures;
    private DateTimeOffset pinRetryAt;
    private sealed record ParentalChoice(string Label, string? Group, ProtectedChannel? Channel);

    private bool IsParentalBlocked(Channel channel) => settings.ParentalControl.Enabled &&
        settings.ParentalControl.IsBlocked(channel.Name, channel.Group,
            settings.ParentalControl.Channels.Count > 0 ? ArchiveStreamKey(channel) : "");

    private PasswordBox CreatePinField(string label) => new()
    {
        MaxLength = 8, Background = Background, Foreground = Foreground,
        Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 5, 0, 8),
        ToolTip = label
    };

    private bool RequestParentalPin(Window owner)
    {
        if (parentalPinPromptOpen || closed) return false;
        parentalPinPromptOpen = true;
        try
        {
            var panel = new StackPanel { Margin = new Thickness(20) };
            panel.Children.Add(new TextBlock { Text = Ui.Text("Введите PIN родительского контроля."), TextWrapping = TextWrapping.Wrap });
            var password = CreatePinField("PIN");
            System.Windows.Automation.AutomationProperties.SetName(password, "PIN");
            panel.Children.Add(password);
            var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
            panel.Children.Add(feedback);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            var confirm = new Button { Content = Ui.Text("Подтвердить"), IsDefault = true };
            var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
            buttons.Children.Add(confirm);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);
            var dialog = CreateTimerWindow(Ui.Text("PIN родительского контроля"), panel, 385, owner);
            dialog.Loaded += (_, _) => password.Focus();
            confirm.Click += (_, _) =>
            {
                if (DateTimeOffset.UtcNow < pinRetryAt)
                {
                    feedback.Text = Ui.Text("Слишком много попыток. Повторите через 30 секунд.");
                    return;
                }
                if (settings.ParentalControl.VerifyPin(password.Password))
                {
                    pinFailures = 0;
                    dialog.DialogResult = true;
                    return;
                }
                if (++pinFailures >= 5)
                {
                    pinFailures = 0;
                    pinRetryAt = DateTimeOffset.UtcNow.AddSeconds(30);
                    feedback.Text = Ui.Text("Слишком много попыток. Повторите через 30 секунд.");
                }
                else feedback.Text = Ui.Text("Неверный PIN.");
                password.Clear();
                password.Focus();
            };
            return dialog.ShowDialog() == true;
        }
        finally { parentalPinPromptOpen = false; }
    }

    private void ShowParentalControls(Window owner)
    {
        var current = settings.ParentalControl;
        if ((current.HasPin || current.Enabled) && !RequestParentalPin(owner)) return;
        var edited = new ParentalControlSettings
        {
            Enabled = current.Enabled, PinSalt = current.PinSalt, PinHash = current.PinHash,
            Groups = [.. current.Groups], Channels = [.. current.Channels]
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        var enabled = new CheckBox { Content = Ui.Text("Включить родительский контроль"), IsChecked = current.Enabled, Foreground = Foreground };
        panel.Children.Add(enabled);
        panel.Children.Add(new TextBlock
        {
            Text = Ui.Text("Для выбранных каналов и групп потребуется PIN. Настройка действует во всех плейлистах."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 12)
        });
        var firstPinLabel = current.HasPin ? Ui.Text("Новый PIN (необязательно)") : Ui.Text("PIN (4–8 цифр)");
        var pin = CreatePinField(firstPinLabel);
        var repeat = CreatePinField(Ui.Text("Повторите PIN"));
        System.Windows.Automation.AutomationProperties.SetName(pin, firstPinLabel);
        System.Windows.Automation.AutomationProperties.SetName(repeat, Ui.Text("Повторите PIN"));
        var pinRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        pinRow.ColumnDefinitions.Add(new ColumnDefinition());
        pinRow.ColumnDefinitions.Add(new ColumnDefinition());
        var firstPinBox = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        firstPinBox.Children.Add(new TextBlock { Text = firstPinLabel });
        firstPinBox.Children.Add(pin);
        var repeatPinBox = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        repeatPinBox.Children.Add(new TextBlock { Text = Ui.Text("Повторите PIN") });
        repeatPinBox.Children.Add(repeat);
        Grid.SetColumn(repeatPinBox, 1);
        pinRow.Children.Add(firstPinBox);
        pinRow.Children.Add(repeatPinBox);
        panel.Children.Add(pinRow);

        var search = new TextBox
        {
            Background = Background, Foreground = Foreground, Padding = new Thickness(8),
            Margin = new Thickness(0, 4, 0, 8)
        };
        System.Windows.Automation.AutomationProperties.SetName(search, Ui.Text("Поиск каналов и групп"));
        panel.Children.Add(new TextBlock { Text = Ui.Text("Поиск каналов и групп") });
        panel.Children.Add(search);
        var available = new ListBox { Height = 180, DisplayMemberPath = nameof(ParentalChoice.Label) };
        var blocked = new ListBox { Height = 180, DisplayMemberPath = nameof(ParentalChoice.Label) };
        var add = new Button { Content = Ui.Text("Заблокировать"), IsEnabled = false, Margin = new Thickness(0, 6, 0, 0) };
        var remove = new Button { Content = Ui.Text("Снять блокировку"), IsEnabled = false, Margin = new Thickness(0, 6, 0, 0) };
        var rules = new Grid();
        rules.ColumnDefinitions.Add(new ColumnDefinition());
        rules.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        left.Children.Add(new TextBlock { Text = Ui.Text("Каналы и группы"), Margin = new Thickness(0, 0, 0, 4) });
        left.Children.Add(available);
        left.Children.Add(add);
        var right = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        right.Children.Add(new TextBlock { Text = Ui.Text("Заблокировано"), Margin = new Thickness(0, 0, 0, 4) });
        right.Children.Add(blocked);
        right.Children.Add(remove);
        Grid.SetColumn(right, 1);
        rules.Children.Add(left);
        rules.Children.Add(right);
        panel.Children.Add(rules);
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(feedback);
        var save = new Button { Content = Ui.Text("Сохранить"), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(save);
        var dialog = CreateTimerWindow(Ui.Text("Родительский контроль"), panel, 690, owner);
        var sources = channels.ToArray();
        bool open = true;
        dialog.Closed += (_, _) => open = false;
        ParentalChoice GroupChoiceFor(string group) => new(Ui.Format($"Группа: {group}"), group, null);
        void RefreshRules()
        {
            var query = search.Text.Trim();
            var groupChoices = sources.Select(channel => channel.Group).Where(group => group.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Where(group => !edited.Groups.Any(item => ParentalControlSettings.Same(item, group)))
                .Select(GroupChoiceFor);
            var channelChoices = sources.DistinctBy(channel => (channel.Name.ToUpperInvariant(), channel.Stream))
                .Where(channel => channel.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !edited.Channels.Any(item => ParentalControlSettings.Same(item.Name, channel.Name)))
                .Select(channel => new ParentalChoice($"{channel.Name} · {channel.PlaylistName}", null,
                    new ProtectedChannel(channel.Name, ArchiveStreamKey(channel))));
            available.ItemsSource = groupChoices.Where(item => item.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Concat(channelChoices).ToArray();
            blocked.ItemsSource = edited.Groups.Select(GroupChoiceFor)
                .Concat(edited.Channels.Select(item => new ParentalChoice(item.Name, null, item))).ToArray();
        }
        search.TextChanged += (_, _) => RefreshRules();
        available.SelectionChanged += (_, _) => add.IsEnabled = available.SelectedItem is ParentalChoice;
        blocked.SelectionChanged += (_, _) => remove.IsEnabled = blocked.SelectedItem is ParentalChoice;
        add.Click += (_, _) =>
        {
            if (available.SelectedItem is not ParentalChoice choice) return;
            if (choice.Group is { } group) edited.Groups.Add(group);
            else if (choice.Channel is { } channel) edited.Channels.Add(channel);
            RefreshRules();
        };
        remove.Click += (_, _) =>
        {
            if (blocked.SelectedItem is not ParentalChoice choice) return;
            if (choice.Group is { } group) edited.Groups.Remove(group);
            else if (choice.Channel is { } channel) edited.Channels.Remove(channel);
            RefreshRules();
        };
        save.Click += (_, _) =>
        {
            edited.Enabled = enabled.IsChecked == true;
            if (pin.Password.Length > 0 || repeat.Password.Length > 0 || (edited.Enabled && !edited.HasPin))
            {
                if (!ParentalControlSettings.IsValidPin(pin.Password) || pin.Password != repeat.Password)
                {
                    feedback.Text = Ui.Text("Введите одинаковый PIN из 4–8 цифр в оба поля.");
                    return;
                }
                edited.SetPin(pin.Password);
            }
            settings.ParentalControl = edited;
            if (!SaveSettings(explicitChange: true))
            {
                settings.ParentalControl = current;
                feedback.Text = Ui.Text("Не удалось сохранить изменения.");
                return;
            }
            authorizedProtectedStream = null;
            if (playingChannel is { } playing && IsParentalBlocked(playing)) Stop_Click(this, new RoutedEventArgs());
            if (manualRecordingChannel is { } recording && IsParentalBlocked(recording)) StopRecording();
            foreach (var timer in settings.ProgrammeTimers.Where(timer => scheduledRecordings.ContainsKey(timer.Id) &&
                edited.IsBlocked(timer.Programme.ChannelName, timer.Programme.Group, timer.Programme.StreamKey)).ToArray())
                FinishProgrammeTimer(timer, Ui.Text("Таймер недоступен для защищённого канала."));
            dialog.Close();
        };
        dialog.Loaded += async (_, _) =>
        {
            var playlists = settings.Playlists.ToArray();
            var pending = playlists.Select(playlist =>
            {
                if (!searchPlaylists.TryGetValue(playlist, out var loading) ||
                    (loading.IsCompletedSuccessfully && loading.Result is null))
                    searchPlaylists[playlist] = loading = ReadSearchPlaylist(playlist);
                return loading;
            }).ToArray();
            var loaded = await Task.WhenAll(pending);
            if (!open || closed) return;
            sources = sources.Concat(loaded.OfType<PlaylistData>().SelectMany(data => data.Channels))
                .DistinctBy(channel => (channel.Name, channel.Stream, channel.Group)).ToArray();
            RefreshRules();
        };
        RefreshRules();
        dialog.ShowDialog();
    }
}
