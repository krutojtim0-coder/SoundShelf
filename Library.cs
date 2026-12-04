using System.IO;
using System.Text.Json;
using System.Windows.Input;

namespace SoundShelf;

public sealed record Shortcut(ModifierKeys Modifiers, Key Key)
{
    public string Display
    {
        get
        {
            var parts = new List<string>();
            if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
            parts.Add(Key is >= Key.D0 and <= Key.D9 ? ((int)(Key - Key.D0)).ToString() : Key.ToString());
            return string.Join(" + ", parts);
        }
    }
}

public sealed class Clip
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public double Seconds { get; set; }
    public Shortcut? Hotkey { get; set; }
    public string FullPath => System.IO.Path.IsPathRooted(Path) ? Path : System.IO.Path.Combine(AppContext.BaseDirectory, Path);
    public string Format => System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
    public string Duration
    {
        get
        {
            var duration = TimeSpan.FromSeconds(Math.Max(0, Seconds));
            if (duration.TotalSeconds < 1)
                return duration.TotalSeconds.ToString("0.00", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + " с";
            return duration.TotalHours >= 1
                ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
                : duration.ToString(@"m\:ss");
        }
    }
    public string HotkeyText => Hotkey?.Display ?? "—";
}

public sealed class Library
{
    public List<Clip> Clips { get; set; } = [];
    public string Monitor { get; set; } = AudioRouter.Default;
    public string? Route { get; set; }
    public string Microphone { get; set; } = AudioRouter.Default;
    public bool Listen { get; set; } = true;
    public double Volume { get; set; } = 0.75;

    private static readonly string DirectoryPath =
        Environment.GetEnvironmentVariable("SOUNDSHELF_DATA_DIR") is { Length: > 0 } dataDirectory
            ? System.IO.Path.GetFullPath(dataDirectory)
            : System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoundShelf");
    private static readonly string SettingsPath = System.IO.Path.Combine(DirectoryPath, "library.json");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IgnoreReadOnlyProperties = true,
        WriteIndented = true
    };

    public static Library Load()
    {
        if (File.Exists(SettingsPath))
            return JsonSerializer.Deserialize<Library>(File.ReadAllText(SettingsPath), JsonOptions)
                ?? throw new InvalidDataException("Файл библиотеки пуст.");

        return new Library
        {
            Clips =
            [
                MakeDemo("Сигнал", "signal", 0.48),
                MakeDemo("Щелчок", "click", 0.28),
                MakeDemo("Подъём", "rise", 0.7)
            ]
        };
    }

    public void Save()
    {
        Directory.CreateDirectory(DirectoryPath);
        var temporaryPath = System.IO.Path.Combine(DirectoryPath, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporaryPath, SettingsPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static Clip MakeDemo(string name, string file, double seconds) =>
        new() { Name = name, Path = $"demo/{file}.wav", Seconds = seconds };
}
