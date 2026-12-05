namespace Sonqelra.Core;

/// <summary>Physical fret count and standard six-string tuning, highest string first.</summary>
public sealed record GuitarConfig
{
    public int Frets { get; }
    public int Capo => 0;
    public IReadOnlyList<int> Tuning => Array.AsReadOnly(new[] { 64, 59, 55, 50, 45, 40 });
    public GuitarConfig(int frets = 22)
    {
        if (frets <= 0) throw new ArgumentOutOfRangeException(nameof(frets), "frets must be positive");
        Frets = frets;
    }
    public static GuitarConfig Standard(int frets = 22) => new(frets);
}

public sealed record TablatureSettings
{
    public GuitarConfig Guitar { get; }
    public string Display => "tab";
    public TablatureSettings(GuitarConfig? guitar = null) => Guitar = guitar ?? new GuitarConfig();
}

public readonly record struct TabEventRef(int TrackIndex, int EventIndex);
public readonly record struct TabPosition(int String, int Fret);
public sealed record TabConstraints(int? String = null, int? Fret = null);

public sealed record TabDiagnostic(string Code, string Message, TabEventRef? Reference = null);

public sealed class TabException(string code, string message, TabEventRef? reference = null, Exception? inner = null)
    : ArgumentException($"{code}: {message}", inner)
{
    public TabDiagnostic Diagnostic { get; } = new(code, message, reference);
    public string Code { get; } = code;
    public TabEventRef? Reference { get; } = reference;
}

/// <summary>Immutable result tied to the event snapshot and settings used for solving.</summary>
public sealed class TabArrangement
{
    public int TrackIndex { get; }
    public TablatureSettings Settings { get; }
    public Rational Duration { get; }
    public IReadOnlyList<Event> Events { get; }
    public IReadOnlyList<TabPosition> Positions { get; }
    public long Cost { get; }
    public string Status => "success";
    public IReadOnlyList<TabDiagnostic> Diagnostics => Array.Empty<TabDiagnostic>();
    public TabArrangement(int trackIndex, TablatureSettings settings, Rational duration,
        IEnumerable<Event> events, IEnumerable<TabPosition> positions, long cost)
    {
        TrackIndex = trackIndex; Settings = settings; Duration = duration;
        Events = Array.AsReadOnly(events.ToArray()); Positions = Array.AsReadOnly(positions.ToArray()); Cost = cost;
    }
}
