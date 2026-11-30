using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;

namespace IptvPlayer;

public partial class MainWindow
{
    private int trackSessionVersion;
    private bool audioRestored;
    private bool subtitlesRestored;

    private void ResetTrackChoices()
    {
        trackSessionVersion++;
        audioRestored = subtitlesRestored = false;
    }

    private string? PlayingTrackKey()
    {
        if (playingChannel is not { } channel) return null;
        var identity = string.IsNullOrWhiteSpace(channel.TvgId) ? channel.Stream.AbsoluteUri :
            string.Join("\n", channel.TvgId, channel.Name, channel.Group);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{playingPlaylistId}\n{identity}")));
    }

    private static int? FindTrack(TrackDescription[] tracks, TrackPreference preference)
    {
        if (preference.Id == -1) return -1;
        var labelMatches = tracks.Where(track => track.Id >= 0 &&
            string.Equals(track.Name, preference.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (labelMatches.Any(track => track.Id == preference.Id)) return preference.Id;
        return labelMatches.Length == 1 ? labelMatches[0].Id : null;
    }

    private void RestoreTrackChoices()
    {
        if (closed || (audioRestored && subtitlesRestored) || player is null ||
            player.State is not (VLCState.Playing or VLCState.Paused) || PlayingTrackKey() is not { } key ||
            !settings.TrackPreferences.TryGetValue(key, out var preferences)) return;
        if (!audioRestored && preferences.Audio is { } audio &&
            FindTrack(player.AudioTrackDescription, audio) is { } audioId)
            audioRestored = player.AudioTrack == audioId || player.SetAudioTrack(audioId);
        if (!subtitlesRestored && preferences.Subtitles is { } subtitles)
        {
            var tracks = player.SpuDescription;
            if (tracks.Any(track => track.Id >= 0) && FindTrack(tracks, subtitles) is { } subtitleId)
                subtitlesRestored = player.Spu == subtitleId || player.SetSpu(subtitleId);
        }
    }

    private void Tracks_Click(object sender, RoutedEventArgs e)
    {
        if (player is null || player.State is not (VLCState.Playing or VLCState.Paused) || PlayingTrackKey() is not { } key)
        {
            Status.Text = Ui.Text("Сначала запустите видео.");
            return;
        }
        var session = trackSessionVersion;
        ComboBox Picker(TrackDescription[] descriptions, int current, bool subtitles)
        {
            var picker = new ComboBox { Foreground = Foreground, Margin = new Thickness(0, 6, 0, 12) };
            if (subtitles) picker.Items.Add(new ComboBoxItem { Content = Ui.Text("Выключены"), Tag = new TrackPreference(-1, "") });
            foreach (var track in descriptions.Where(track => track.Id >= 0))
                picker.Items.Add(new ComboBoxItem { Content = track.Name, Tag = new TrackPreference(track.Id, track.Name) });
            picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                item.Tag is TrackPreference preference && preference.Id == current);
            picker.IsEnabled = picker.Items.Count > (subtitles ? 1 : 0);
            if (!picker.IsEnabled && !subtitles) picker.Items.Add(new ComboBoxItem { Content = Ui.Text("Нет доступных дорожек") });
            if (picker.SelectedIndex < 0 && picker.Items.Count > 0 && (!picker.IsEnabled || subtitles)) picker.SelectedIndex = 0;
            return picker;
        }
        var audio = Picker(player.AudioTrackDescription, player.AudioTrack, subtitles: false);
        var subtitles = Picker(player.SpuDescription, player.Spu, subtitles: true);
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var save = new Button { Content = Ui.Text("Применить"), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = Ui.Text("Звуковая дорожка") });
        panel.Children.Add(audio);
        panel.Children.Add(new TextBlock { Text = Ui.Text("Субтитры") });
        panel.Children.Add(subtitles);
        panel.Children.Add(feedback);
        panel.Children.Add(save);
        var dialog = CreateTimerWindow(Ui.Text("Звук и субтитры"), panel, 440);
        save.Click += (_, _) =>
        {
            if (closed || session != trackSessionVersion)
            {
                feedback.Text = Ui.Text("Поток изменился. Откройте список дорожек заново.");
                return;
            }
            settings.TrackPreferences.TryGetValue(key, out var previous);
            var selectedAudio = audio.IsEnabled ? (audio.SelectedItem as ComboBoxItem)?.Tag as TrackPreference : null;
            var selectedSubtitles = subtitles.IsEnabled ? (subtitles.SelectedItem as ComboBoxItem)?.Tag as TrackPreference : null;
            bool audioOk = selectedAudio is null || player.AudioTrack == selectedAudio.Id || player.SetAudioTrack(selectedAudio.Id);
            bool subtitleOk = selectedSubtitles is null || player.Spu == selectedSubtitles.Id || player.SetSpu(selectedSubtitles.Id);
            if (selectedAudio is not null && audioOk) audioRestored = true;
            if (selectedSubtitles is not null && subtitleOk) subtitlesRestored = true;
            settings.TrackPreferences[key] = new ChannelTrackPreferences(
                audioOk ? selectedAudio ?? previous?.Audio : previous?.Audio,
                subtitleOk ? selectedSubtitles ?? previous?.Subtitles : previous?.Subtitles);
            SaveSettings(explicitChange: true);
            if (audioOk && subtitleOk) dialog.Close();
            else feedback.Text = Ui.Text("Не удалось переключить одну из дорожек.");
        };
        dialog.ShowDialog();
    }
}
