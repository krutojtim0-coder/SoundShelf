using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace SoundShelf;

public partial class MainWindow : Window
{
    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
        { ".wav", ".mp3", ".m4a", ".aac", ".wma" };
    private readonly AudioRouter audio = new();
    private readonly Dictionary<Clip, int> registered = [];
    private readonly ObservableCollection<Clip> clips;
    private readonly ICollectionView view;
    private readonly Library library;
    private readonly bool canSave;
    private Hotkeys? hotkeys;
    private bool ready;
    private bool settingDevices;
    private string? startupError;

    public MainWindow()
    {
        try
        {
            library = Library.Load();
            canSave = true;
        }
        catch (Exception error)
        {
            library = new Library();
            startupError = $"Не удалось открыть библиотеку. Сохранение отключено. {error.Message}";
        }

        clips = new ObservableCollection<Clip>(library.Clips);
        view = CollectionViewSource.GetDefaultView(clips);
        InitializeComponent();
        view.Filter = item => item is Clip clip && clip.Name.Contains(Search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase);
        Clips.ItemsSource = view;
        audio.Faulted += message => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (message.StartsWith("Микрофон отключился.", StringComparison.Ordinal))
                MixMicrophone.IsChecked = false;
            SetStatus(message);
        }));
    }

    private void OnSourceInitialized(object? sender, EventArgs args)
    {
        hotkeys = new Hotkeys((HwndSource)PresentationSource.FromVisual(this));
        int unavailable = RegisterSavedHotkeys();
        if (unavailable > 0 && startupError is null)
            startupError = $"Занятые комбинации клавиш: {unavailable}. Их можно изменить в библиотеке.";
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Listen.IsChecked = library.Listen;
        Volume.Value = Math.Clamp(library.Volume, 0, 1) * 100;
        RefreshDevices();
        ready = true;
        UpdateRouteControls();
        UpdateVolumeLabel();
        UpdateList();
        SetStatus(startupError ?? "Готово");
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        ready = false;
        SaveLibrary();
        hotkeys?.Dispose();
        audio.Dispose();
    }

    private void OnImport(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog
        {
            Title = "Добавить звуки",
            Filter = "Аудио (*.wav;*.mp3;*.m4a;*.aac;*.wma)|*.wav;*.mp3;*.m4a;*.aac;*.wma",
            Multiselect = true
        };
        if (picker.ShowDialog(this) == true)
            Import(picker.FileNames);
    }

    private void OnDragOver(object sender, DragEventArgs args)
    {
        args.Effects = args.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs args)
    {
        if (args.Data.GetData(DataFormats.FileDrop) is string[] files)
            Import(files);
    }

    private void Import(IEnumerable<string> files)
    {
        int added = 0;
        int duplicates = 0;
        var errors = new List<string>();
        var knownPaths = new HashSet<string>(clips.Select(clip => clip.FullPath), StringComparer.OrdinalIgnoreCase);
        Clip? last = null;

        foreach (string path in files)
        {
            try
            {
                string fullPath = Path.GetFullPath(path);
                if (knownPaths.Contains(fullPath))
                {
                    duplicates++;
                    continue;
                }
                if (!Supported.Contains(Path.GetExtension(fullPath)))
                    throw new NotSupportedException("Неподдерживаемый формат.");
                double duration = AudioRouter.DurationOf(fullPath).TotalSeconds;
                last = new Clip { Name = Path.GetFileNameWithoutExtension(fullPath), Path = fullPath, Seconds = duration };
                knownPaths.Add(fullPath);
                clips.Add(last);
                added++;
            }
            catch (Exception error)
            {
                errors.Add($"{Path.GetFileName(path)} — {error.Message}");
            }
        }

        if (last is not null)
        {
            Search.Clear();
            Clips.SelectedItem = last;
            Clips.ScrollIntoView(last);
        }
        UpdateList();
        var summary = new List<string> { $"Добавлено: {added}" };
        if (duplicates > 0) summary.Add($"уже в библиотеке: {duplicates}");
        if (errors.Count > 0) summary.Add($"ошибок: {errors.Count}");
        bool saved = added == 0 || SaveLibrary();
        if (saved)
            SetStatus(string.Join(" · ", summary));
        if (errors.Count > 0)
        {
            string details = string.Join(Environment.NewLine, errors.Take(8));
            if (errors.Count > 8) details += $"{Environment.NewLine}+ ещё {errors.Count - 8}";
            MessageBox.Show(this, details, "Импорт аудио", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnClipSelected(object sender, SelectionChangedEventArgs args) => UpdateSelection();

    private void OnSearch(object sender, TextChangedEventArgs args)
    {
        if (!ready) return;
        view.Refresh();
        UpdateList();
    }

    private void UpdateList()
    {
        int visible = view.Cast<Clip>().Count();
        CountText.Text = visible == clips.Count ? $"Звуков: {clips.Count}" : $"Показано: {visible} из {clips.Count}";
        EmptyMessage.Text = clips.Count == 0 ? "Добавьте первый звук" : "Ничего не найдено";
        EmptyMessage.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        bool hasClip = Clips.SelectedItem is Clip;
        foreach (var button in new[] { PlayButton, RenameButton, HotkeyButton, RemoveButton })
            if (button is not null) button.IsEnabled = hasClip;
    }

    private void OnPlayRow(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: Clip clip })
        {
            Clips.SelectedItem = clip;
            Play(clip);
        }
    }

    private void OnPlay(object sender, RoutedEventArgs args)
    {
        if (Clips.SelectedItem is Clip clip) Play(clip);
    }

    private void OnListKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && args.OriginalSource is not Button && Clips.SelectedItem is Clip clip)
        {
            args.Handled = true;
            Play(clip);
        }
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource is not DependencyObject origin) return;
        var container = ItemsControl.ContainerFromElement(Clips, origin) as ListBoxItem;
        if (container?.DataContext is Clip clip && FindButton(origin, container) is null)
            Play(clip);
    }

    private static Button? FindButton(DependencyObject? element, DependencyObject boundary)
    {
        while (element is not null && element != boundary)
        {
            if (element is Button button) return button;
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }

    private void Play(Clip clip)
    {
        try
        {
            audio.Play(clip.FullPath, library.Monitor, library.Route, library.Listen);
            SetStatus($"▶  {clip.Name}");
        }
        catch (Exception error)
        {
            SetStatus($"Не удалось проиграть «{clip.Name}». {error.Message}");
        }
    }

    private void OnStop(object sender, RoutedEventArgs args)
    {
        audio.StopClips();
        SetStatus("Звуки остановлены");
    }

    private void OnRename(object sender, RoutedEventArgs args)
    {
        if (Clips.SelectedItem is not Clip clip) return;
        var name = new TextBox { Text = clip.Name, MaxLength = 120, Padding = new Thickness(7), FontSize = 15 };
        var dialog = CreateDialog("Переименовать звук", name, "Сохранить");
        dialog.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(name.Text)) return;
        clip.Name = name.Text.Trim();
        RefreshClip(clip);
        SaveLibrary();
    }

    private void OnHotkey(object sender, RoutedEventArgs args)
    {
        if (Clips.SelectedItem is not Clip clip || hotkeys is null) return;

        var label = new TextBlock
        {
            Text = clip.HotkeyText, FontSize = 22, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 15)
        };
        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = "Нажмите комбинацию с Ctrl или Alt. Например, Ctrl + Alt + 1.",
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(label);
        Shortcut? next = clip.Hotkey;
        var dialog = CreateDialog("Глобальная горячая клавиша", body, "Сохранить", () =>
        {
            next = null;
            label.Text = "—";
        });

        dialog.PreviewKeyDown += (_, keyArgs) =>
        {
            var modifiers = Keyboard.Modifiers;
            if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
                return;
            var key = keyArgs.Key == Key.System ? keyArgs.SystemKey : keyArgs.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift
                or Key.RightShift or Key.LWin or Key.RWin or Key.None or Key.ImeProcessed
                or Key.DeadCharProcessed or Key.Escape or Key.Tab)
                return;
            next = new Shortcut(modifiers, key);
            label.Text = next.Display;
            keyArgs.Handled = true;
        };

        foreach (int id in registered.Values) hotkeys.Remove(id);
        registered.Clear();
        bool accepted;
        try { accepted = dialog.ShowDialog() == true; }
        finally { RegisterSavedHotkeys(); }
        if (!accepted || (next == clip.Hotkey && registered.ContainsKey(clip))) return;

        int? newId = null;
        if (next is not null)
        {
            if (clips.Any(other => other != clip && other.Hotkey == next) ||
                (newId = hotkeys.Register(next, () => Play(clip))) is null)
            {
                MessageBox.Show(this, $"Комбинация {next.Display} занята или зарезервирована Windows.",
                    "Горячая клавиша", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }

        if (registered.Remove(clip, out int oldId)) hotkeys.Remove(oldId);
        if (newId is int idToKeep) registered.Add(clip, idToKeep);
        clip.Hotkey = next;
        RefreshClip(clip);
        if (SaveLibrary())
            SetStatus(next is null ? "Горячая клавиша снята" : $"Назначено: {next.Display}");
    }

    private Window CreateDialog(string title, FrameworkElement body, string confirm, Action? clear = null)
    {
        var dialog = new Window
        {
            Owner = this, Title = title, Width = 390, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, Background = Background, Foreground = Foreground, FontSize = FontSize
        };
        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(body);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 13, 0, 0) };
        if (clear is not null)
        {
            var reset = new Button { Content = "Снять", Style = (Style)FindResource("Button"), Margin = new Thickness(0, 0, 6, 0) };
            reset.Click += (_, _) => clear();
            actions.Children.Add(reset);
        }
        actions.Children.Add(new Button { Content = "Отмена", IsCancel = true, Style = (Style)FindResource("Button"), Margin = new Thickness(0, 0, 6, 0) });
        var accept = new Button { Content = confirm, IsDefault = true, Style = (Style)FindResource("Primary") };
        accept.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(accept);
        content.Children.Add(actions);
        dialog.Content = content;
        return dialog;
    }

    private int RegisterSavedHotkeys()
    {
        int unavailable = 0;
        if (hotkeys is null) return 0;
        foreach (var clip in clips)
        {
            if (clip.Hotkey is not { } shortcut) continue;
            if (hotkeys.Register(shortcut, () => Play(clip)) is int id)
                registered.Add(clip, id);
            else
                unavailable++;
        }
        return unavailable;
    }

    private void RefreshClip(Clip clip)
    {
        view.Refresh();
        Clips.SelectedItem = clip;
        UpdateList();
    }

    private void OnRemove(object sender, RoutedEventArgs args)
    {
        if (Clips.SelectedItem is not Clip clip) return;
        if (registered.Remove(clip, out int id)) hotkeys?.Remove(id);
        clips.Remove(clip);
        UpdateList();
        if (SaveLibrary())
            SetStatus($"Убрано из библиотеки: {clip.Name}");
    }

    private void OnRefreshDevices(object sender, RoutedEventArgs args)
    {
        if (RefreshDevices())
        {
            ApplyRouting();

        }
    }

    private bool RefreshDevices()
    {
        settingDevices = true;
        try
        {
            var speakers = AudioRouter.ListDevices(DataFlow.Render);
            var inputs = AudioRouter.ListDevices(DataFlow.Capture);
            Populate(Monitor, new Device(AudioRouter.Default, "Выход по умолчанию"), speakers, library.Monitor);
            Populate(Route, new Device(null, "Только локально"), speakers, library.Route);
            Populate(Microphone, new Device(AudioRouter.Default, "Микрофон по умолчанию"), inputs, library.Microphone);
            return true;
        }
        catch (Exception error)
        {
            string message = $"Не удалось получить список аудиоустройств. {error.Message}";
            if (!ready) startupError ??= message;
            SetStatus(message);
            return false;
        }
        finally
        {
            settingDevices = false;
        }
    }

    private static void Populate(ComboBox field, Device first, IReadOnlyList<Device> devices, string? selectedId)
    {
        List<Device> choices = [first, .. devices];
        var selected = choices.FirstOrDefault(device => device.Id == selectedId);
        if (selected is null)
        {
            selected = new Device(selectedId, "Устройство недоступно");
            choices.Add(selected);
        }
        field.ItemsSource = choices;
        field.SelectedItem = selected;
    }

    private void OnRouteChanged(object sender, RoutedEventArgs args)
    {
        if (!ready || settingDevices) return;
        library.Monitor = (Monitor.SelectedItem as Device)?.Id ?? AudioRouter.Default;
        library.Route = (Route.SelectedItem as Device)?.Id;
        library.Microphone = (Microphone.SelectedItem as Device)?.Id ?? AudioRouter.Default;
        library.Listen = Listen.IsChecked == true;
        UpdateRouteControls();
        ApplyRouting();
    }

    private void UpdateRouteControls()
    {
        Listen.IsEnabled = library.Route is not null;
        MixMicrophone.IsEnabled = library.Route is not null;
        if (library.Route is null) MixMicrophone.IsChecked = false;
    }

    private void ApplyRouting()
    {
        audio.Reset();
        ApplyMicrophone();
    }

    private void OnMicrophoneChanged(object sender, RoutedEventArgs args)
    {
        if (ready) ApplyMicrophone();
    }

    private void ApplyMicrophone()
    {
        try
        {
            if (MixMicrophone.IsChecked == true && library.Route is { } route)
            {
                audio.EnableMicrophone(library.Microphone, route);
                SetStatus("Микрофон передаётся на выход голосового чата");
            }
            else
            {
                audio.DisableMicrophone();
                SetStatus(library.Route is null ? "Локальное воспроизведение" : "Выбран выход для голосового чата");
            }
        }
        catch (Exception error)
        {
            MixMicrophone.IsChecked = false;
            SetStatus($"Не удалось включить микрофон. {error.Message}");
        }
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        if (VolumeText is null) return;
        if (ready) library.Volume = Volume.Value / 100;
        UpdateVolumeLabel();
    }

    private void UpdateVolumeLabel()
    {
        VolumeText.Text = $"{Volume.Value:0}%";
        audio.Volume = (float)(Volume.Value / 100);
    }

    private bool SaveLibrary()
    {
        if (!canSave) return false;
        try
        {
            library.Clips = clips.ToList();
            library.Save();
            return true;
        }
        catch (Exception error)
        {
            SetStatus($"Не удалось сохранить библиотеку. {error.Message}");
            return false;
        }
    }

    private void SetStatus(string message)
    {
        Status.Text = message;
        Status.ToolTip = message;
    }
}
