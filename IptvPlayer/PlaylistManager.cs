using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;

namespace IptvPlayer;

public static class PlaylistManager
{
    public static Window Create(Window owner, List<SavedPlaylist> playlists,
        Func<SavedPlaylist?, SavedPlaylist?, Task<bool>> change, Action<Window, SavedPlaylist>? editEpg = null)
    {
        var list = new ListBox { Height = 160, Margin = new Thickness(0, 10, 0, 16) };
        var row = new FrameworkElementFactory(typeof(StackPanel));
        var rowName = new FrameworkElementFactory(typeof(TextBlock));
        rowName.SetBinding(TextBlock.TextProperty, new Binding(nameof(SavedPlaylist.Name)));
        row.AppendChild(rowName);
        var rowEpg = new FrameworkElementFactory(typeof(TextBlock));
        rowEpg.SetBinding(TextBlock.TextProperty, new Binding(nameof(SavedPlaylist.EpgStatusText)));
        rowEpg.SetValue(TextBlock.FontSizeProperty, 12.0);
        rowEpg.SetValue(UIElement.OpacityProperty, 0.8);
        row.AppendChild(rowEpg);
        var rowSources = new FrameworkElementFactory(typeof(TextBlock));
        rowSources.SetBinding(TextBlock.TextProperty, new Binding(nameof(SavedPlaylist.EpgSourceText)));
        rowSources.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        rowSources.SetValue(TextBlock.FontSizeProperty, 12.0);
        row.AppendChild(rowSources);
        list.ItemTemplate = new DataTemplate(typeof(SavedPlaylist)) { VisualTree = row };
        TextBox Input() => new() { Background = new SolidColorBrush(Color.FromRgb(21, 25, 31)),
            Foreground = Brushes.WhiteSmoke, CaretBrush = Brushes.WhiteSmoke, BorderThickness = new Thickness(0),
            Padding = new Thickness(9), Margin = new Thickness(0, 6, 0, 12) };
        var name = Input(); var source = Input();
        TextBox Link(string label, string property)
        {
            var field = Input();
            field.IsReadOnly = true;
            field.SetBinding(TextBox.TextProperty, new Binding($"SelectedItem.{property}")
            {
                Source = list, Mode = BindingMode.OneWay, TargetNullValue = "—", FallbackValue = "—"
            });
            System.Windows.Automation.AutomationProperties.SetName(field, label);
            return field;
        }
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
        var actions = new WrapPanel();
        Button Button(string title) { var button = new Button { Content = title, Margin = new Thickness(0, 0, 8, 8) }; actions.Children.Add(button); return button; }
        var add = Button(Ui.Text("Новый")); var save = Button(Ui.Text("Сохранить"));
        var configureEpg = Button(Ui.Text("Управление EPG…"));
        configureEpg.Visibility = editEpg is null ? Visibility.Collapsed : Visibility.Visible;
        var remove = Button(Ui.Text("Удалить")); var close = Button(Ui.Text("Закрыть"));
        var browse = new Button { Content = Ui.Text("Выбрать файл…"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 16) };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = Ui.Text("Плейлисты"), FontSize = 22, FontWeight = FontWeights.Bold });
        panel.Children.Add(list);
        panel.Children.Add(new TextBlock { Text = Ui.Text("Ссылка на EPG поставщика") });
        panel.Children.Add(Link(Ui.Text("Ссылка на EPG поставщика"), nameof(SavedPlaylist.ProviderEpgDisplay)));
        panel.Children.Add(new TextBlock { Text = Ui.Text("Активная резервная ссылка EPG") });
        panel.Children.Add(Link(Ui.Text("Активная резервная ссылка EPG"), nameof(SavedPlaylist.BackupEpgSource)));
        panel.Children.Add(new TextBlock { Text = Ui.Text("Название плейлиста") }); panel.Children.Add(name);
        panel.Children.Add(new TextBlock { Text = Ui.Text("Ссылка HTTP/HTTPS или путь к M3U") }); panel.Children.Add(source);
        panel.Children.Add(browse); panel.Children.Add(actions); panel.Children.Add(status);
        var dialog = new Window { Title = Ui.Text("Настройки — Плейлисты"), Width = 600,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, Content = panel,
            Background = owner.Background, Foreground = owner.Foreground, Resources = owner.Resources,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        void Refresh(SavedPlaylist? selected) { list.ItemsSource = playlists.ToArray(); list.SelectedItem = selected; }
        list.SelectionChanged += (_, _) =>
        {
            var selected = list.SelectedItem as SavedPlaylist;
            name.Text = selected?.Name ?? ""; source.Text = selected?.Source ?? "";
            remove.IsEnabled = configureEpg.IsEnabled = selected is not null; status.Text = "";
        };
        browse.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Filter = Ui.Text("Плейлисты|*.m3u;*.m3u8") };
            if (picker.ShowDialog(dialog) == true) source.Text = picker.FileName;
        };
        add.Click += (_, _) => { list.SelectedItem = null; name.Clear(); source.Clear(); name.Focus(); };
        configureEpg.Click += (_, _) =>
        {
            if (list.SelectedItem is SavedPlaylist selected) editEpg?.Invoke(dialog, selected);
        };
        async Task Apply(bool deleting)
        {
            var selected = list.SelectedItem as SavedPlaylist;
            SavedPlaylist? replacement = null;
            if (!deleting)
            {
                var title = name.Text.Trim(); var location = source.Text.Trim();
                if (title.Length == 0 || location.Length == 0) { status.Text = Ui.Text("Укажите название и источник плейлиста."); return; }
                if (!RemoteSource.IsUrl(location) && !File.Exists(location)) { status.Text = Ui.Text("Выберите существующий файл или ссылку HTTP/HTTPS."); return; }
                if (playlists.Any(p => p != selected && string.Equals(p.Name, title, StringComparison.OrdinalIgnoreCase)))
                { status.Text = Ui.Text("Такое название уже есть. Укажите другое."); return; }
                replacement = new SavedPlaylist
                {
                    Id = selected?.Id ?? Guid.NewGuid().ToString("N"), Name = title, Source = location,
                    BackupEpgSource = selected?.BackupEpgSource, BackupEpgSources = selected?.BackupEpgSources.ToList() ?? []
                };
            }
            else if (selected is null) return;
            panel.IsEnabled = false; status.Text = deleting ? Ui.Text("Удаление…") : Ui.Text("Загрузка плейлиста…");
            try
            {
                if (await change(selected, replacement)) { Refresh(replacement); status.Text = deleting ? Ui.Text("Плейлист убран из плеера. Исходный файл сохранён.") : Ui.Text("Плейлист сохранён."); }
                else status.Text = Ui.Text("Не удалось загрузить плейлист. Проверьте файл или ссылку.");
            }
            catch (InvalidOperationException error) { status.Text = error.Message; }
            catch { status.Text = Ui.Text("Не удалось сохранить изменения."); }
            finally { panel.IsEnabled = true; }
        }
        save.Click += async (_, _) => await Apply(false);
        remove.Click += async (_, _) => await Apply(true);
        close.Click += (_, _) => dialog.Close();
        Refresh(playlists.FirstOrDefault()); remove.IsEnabled = configureEpg.IsEnabled = list.SelectedItem is not null;
        return dialog;
    }
}
