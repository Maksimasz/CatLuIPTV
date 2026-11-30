using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace IptvPlayer;

public partial class MainWindow
{
    private sealed record GuideDiagnosticSource(GuideSource Id, string Name, string? Path, bool Loaded);

    private void EpgDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (Channels.SelectedItem is not Channel channel)
        {
            Status.Text = Ui.Text("Выберите канал");
            return;
        }
        var active = settings.Playlists.FirstOrDefault(item => item.Id == settings.ActivePlaylistId);
        var selectedDay = archiveMode && ArchiveDate.SelectedItem is ArchiveDay day ? day.Date : (DateTime?)null;
        var match = epg?.MatchDetails(channel);
        string? Cache(string? address) => address is not null && RemoteSource.IsUrl(address)
            ? RemoteSource.CachePath(address, ".xml.gz") : address;
        string Existing(string cache, params string[] alternatives) =>
            File.Exists(cache) ? cache : alternatives.Select(file => Path.Combine(AppPaths.ResourcesDirectory, file))
                .FirstOrDefault(File.Exists) ?? cache;
        var sources = new[]
        {
            new GuideDiagnosticSource(GuideSource.Provider, Ui.Text("EPG поставщика"), Cache(playlistEpgUrl), playlistEpg is not null),
            new GuideDiagnosticSource(GuideSource.PlaylistBackup, Ui.Text("Резерв плейлиста"), Cache(active?.BackupEpgSource), playlistBackupEpg is not null),
            new GuideDiagnosticSource(GuideSource.Main, Ui.Text("Основной EPG"), Cache(settings.EpgPath), primaryEpgLoaded),
            new GuideDiagnosticSource(GuideSource.Israel, Ui.Text("Израиль"), Existing(EpgUpdater.IsraelPath, "epg-il.xml"), israelEpg is not null),
            new GuideDiagnosticSource(GuideSource.Regional, Ui.Text("Дополнительный EPG"), Existing(EpgUpdater.RegionalPath, "epg-zahaujlugl.xml"), regionalEpg is not null),
            new GuideDiagnosticSource(GuideSource.Bcu, "BCU Media", Existing(EpgUpdater.BcuPath, "epg (1).xml.gz"), bcuEpg is not null),
            new GuideDiagnosticSource(GuideSource.Iptvx, "IPTVX.one", Existing(EpgUpdater.IptvxPath, "epg (2).xml.gz", Path.Combine("epg (2).xml", "epg.xml")), iptvxEpg is not null),
            new GuideDiagnosticSource(GuideSource.Tvteam, "TVTeam", Existing(EpgUpdater.TvteamPath, "7.2.xml"), tvteamEpg is not null),
            new GuideDiagnosticSource(GuideSource.Default, "EPG.ONE", HasCustomEpg ? EpgUpdater.TargetPath : null, defaultEpg is not null)
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = channel.Name, FontSize = 19, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var outcome = !sources.Any(source => source.Loaded) ? Ui.Text("Данные EPG пока не загружены.") :
            match is null ? Ui.Text("Канал не сопоставился ни с одним загруженным источником.") :
            selectedDay is { } date
                ? epg!.Archive(match.Value.Id, channel, date, DateTimeOffset.UtcNow).Any()
                    ? Ui.Text("За выбранный день есть передачи для архива.")
                    : Ui.Format($"За {date:dd.MM.yyyy} нет передач, доступных в архиве.")
                : epg!.Upcoming(match.Value.Id).Any() ? Ui.Text("Есть текущие или будущие передачи.")
                    : Ui.Text("Канал сопоставлен, но актуальных передач нет.");
        panel.Children.Add(new TextBlock { Text = outcome, Margin = new Thickness(0, 6, 0, 12), TextWrapping = TextWrapping.Wrap });
        if (match is { } resolved)
        {
            var name = sources.Single(source => source.Id == resolved.Source).Name;
            panel.Children.Add(new TextBlock
            {
                Text = Ui.Format($"Используется: {name}"), FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("Accent"), TextWrapping = TextWrapping.Wrap
            });
        }
        var rows = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var source in sources.Where(source => source.Path is not null || source.Id is GuideSource.Provider or GuideSource.PlaylistBackup))
        {
            var unavailable = (source.Id == GuideSource.Provider && active?.EpgStatus == PlaylistEpgStatus.Unavailable) ||
                (source.Id == GuideSource.PlaylistBackup && active?.BackupEpgState == Ui.Text("недоступен"));
            var state = source.Path is null ? Ui.Text("Не настроен") : source.Loaded ? Ui.Text("Загружен") :
                unavailable ? Ui.Text("Источник недоступен") :
                File.Exists(source.Path) ? Ui.Text("Файл сохранён, но EPG не загружен") : Ui.Text("Нет загруженных данных");
            if (source.Loaded && source.Id is GuideSource.Provider or GuideSource.PlaylistBackup)
            {
                var schedule = epg?.PlaylistSchedule(channel, source.Id == GuideSource.PlaylistBackup);
                state = schedule is null ? Ui.Text("Канал не сопоставился") :
                    (selectedDay is { } requested
                        ? !schedule.Any(p => p.Start.ToLocalTime().Date == requested)
                        : !schedule.Any(p => p.Stop > DateTimeOffset.UtcNow))
                        ? Ui.Text("Нет расписания на нужное время") : Ui.Text("Расписание найдено");
            }
            var timestamp = source.Path is { } path && File.Exists(path)
                ? Ui.Format($" · данные от {File.GetLastWriteTime(path):dd.MM.yyyy HH:mm}") : "";
            rows.Children.Add(new TextBlock
            {
                Text = $"{source.Name} · {state}{timestamp}", Margin = new Thickness(0, 0, 0, 7), TextWrapping = TextWrapping.Wrap
            });
        }
        panel.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 290, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var close = new Button { Content = Ui.Text("Закрыть"), IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(close);
        var dialog = CreateTimerWindow(Ui.Text("Диагностика EPG…").TrimEnd('…'), panel, 580);
        close.Click += (_, _) => dialog.Close();
        dialog.ShowDialog();
    }
}
