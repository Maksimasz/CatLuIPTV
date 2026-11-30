using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace IptvPlayer;

public partial class MainWindow
{
    private void SettingsBackup_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        var urls = new CheckBox { Content = Ui.Text("Включить ссылки подписок и EPG"), Foreground = Foreground };
        panel.Children.Add(urls);
        panel.Children.Add(new TextBlock
        {
            Text = Ui.Text("Без этой опции экспортируются настройки, избранное и локальные пути. Ссылки могут содержать ключи доступа."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12)
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var export = new Button { Content = Ui.Text("Экспортировать…") };
        var import = new Button { Content = Ui.Text("Импортировать…"), Margin = new Thickness(8, 0, 0, 0) };
        actions.Children.Add(export);
        actions.Children.Add(import);
        panel.Children.Add(actions);
        var feedback = new TextBlock { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(feedback);
        var dialog = CreateTimerWindow(Ui.Text("Резервная копия настроек…").TrimEnd('…'), panel, 500);
        export.Click += (_, _) =>
        {
            var picker = new SaveFileDialog { FileName = "CatLu-IPTV-settings.json", Filter = "JSON (*.json)|*.json",
                DefaultExt = ".json", AddExtension = true };
            if (picker.ShowDialog(dialog) != true) return;
            try
            {
                if (string.Equals(Path.GetFullPath(picker.FileName), SettingsPath, StringComparison.OrdinalIgnoreCase))
                    throw new IOException();
                SettingsBackup.Create(settings, urls.IsChecked == true).Save(picker.FileName);
                feedback.Text = Ui.Text("Резервная копия сохранена.");
            }
            catch { feedback.Text = Ui.Text("Не удалось сохранить резервную копию."); }
        };
        import.Click += async (_, _) =>
        {
            if (settings.ParentalControl.Enabled && !RequestParentalPin(dialog)) return;
            if (restoring)
            {
                feedback.Text = Ui.Text("Дождитесь загрузки плеера и повторите импорт.");
                return;
            }
            var picker = new OpenFileDialog { Filter = "JSON (*.json)|*.json" };
            if (picker.ShowDialog(dialog) != true) return;
            SettingsBackup backup;
            try { backup = SettingsBackup.Read(picker.FileName); }
            catch
            {
                feedback.Text = Ui.Text("Не удалось прочитать резервную копию CatLu IPTV.");
                return;
            }
            var confirmed = MessageBox.Show(dialog,
                Ui.Text("Объединить плейлисты, источники EPG и избранное и применить настройки из файла? Сначала будет сохранена копия текущих настроек."),
                Ui.Text("Импорт настроек"), MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (confirmed != MessageBoxResult.OK) return;
            var previous = settings;
            try
            {
                var merged = backup.Merge(previous);
                previous.Save(Path.Combine(AppPaths.DataDirectory, $"player-settings.before-import.{Guid.NewGuid():N}.bak"));
                merged.Save(SettingsPath);
                settings = merged;
            }
            catch
            {
                feedback.Text = Ui.Text("Не удалось применить резервную копию.");
                return;
            }
            dialog.Close();
            await ApplyImportedSettings(previous);
        };
        dialog.ShowDialog();
    }

    private async Task ApplyImportedSettings(PlayerSettings previous)
    {
        epgUpdateCancellation?.Cancel();
        searchPlaylists.Clear();
        var previousGroup = settings.SelectedGroup;
        var samePlaylist = settings.ActivePlaylistId == previous.ActivePlaylistId;
        ClearPlaylistChannels();
        settings.SelectedGroup = previousGroup;
        if (samePlaylist)
        {
            settings.ChannelName = previous.ChannelName;
            settings.ChannelGroup = previous.ChannelGroup;
        }
        RefreshPlaylistSelector();
        ApplyVideoClockSettings();
        var playlistLoaded = settings.PlaylistPath is not { } source || await LoadPlaylist(source);
        if (closed) return;
        if (settings.EpgPath != previous.EpgPath)
        {
            epg = null;
            primaryEpgLoaded = false;
            AttachSupplementalEpg();
            UpdateGuide();
            if (settings.EpgPath is { } guide) await LoadEpg(guide);
        }
        if (closed) return;
        SaveSettings();
        Status.Text = playlistLoaded ? Ui.Text("Настройки импортированы.") :
            Ui.Text("Настройки импортированы, но не удалось открыть выбранный плейлист.");
        if (Ui.NeedsRestart(settings.Language) && CreateLanguageRestartDialog(this).ShowDialog() == true)
            RestartPlayer();
    }
}
