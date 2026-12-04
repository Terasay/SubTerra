using System.ComponentModel;
using System.IO;

namespace SubTerra.Localization;

public enum UiLanguage
{
    Russian,
    Kazakh,
    English
}

public sealed class InterfaceLanguage : INotifyPropertyChanged
{
    private sealed record Translation(string English, string Kazakh);
    private static readonly Lazy<Dictionary<string, Translation>> Catalog = new(LoadCatalog);
    private UiLanguage _current;

    public static InterfaceLanguage Shared { get; } = new();
    public UiLanguage Current
    {
        get => _current;
        set
        {
            if (!Enum.IsDefined(value) || _current == value) return;
            _current = value;
            PropertyChanged?.Invoke(this, new(nameof(Current)));
            PropertyChanged?.Invoke(this, new(nameof(IsRussian)));
            PropertyChanged?.Invoke(this, new(nameof(IsKazakh)));
            PropertyChanged?.Invoke(this, new(nameof(IsEnglish)));
        }
    }
    public bool IsRussian => Current == UiLanguage.Russian;
    public bool IsKazakh => Current == UiLanguage.Kazakh;
    public bool IsEnglish => Current == UiLanguage.English;
    public event PropertyChangedEventHandler? PropertyChanged;

    public static string Translate(string source) => Shared.GetText(source);

    public static string Format(string source, params object?[] arguments) =>
        string.Format(Translate(source), arguments);

    internal string GetText(string source)
    {
        if (Current == UiLanguage.Russian || !Catalog.Value.TryGetValue(source, out var row)) return source;
        return Current == UiLanguage.Kazakh ? row.Kazakh : row.English;
    }

    private static Dictionary<string, Translation> LoadCatalog()
    {
        using var stream = typeof(InterfaceLanguage).Assembly.GetManifestResourceStream("SubTerra.Localization.UiText.tsv")
            ?? throw new InvalidOperationException("The interface translation catalog is missing.");
        using var reader = new StreamReader(stream);
        var rows = new Dictionary<string, Translation>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
            var columns = line.Split('\t');
            if (columns.Length != 3 || columns.Any(string.IsNullOrWhiteSpace) ||
                !rows.TryAdd(columns[0], new(columns[1], columns[2])))
                throw new InvalidDataException($"Invalid interface translation: {line}");
        }
        return rows;
    }
}
