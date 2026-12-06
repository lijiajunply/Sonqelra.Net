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
    public int MinFret { get; }
    public int? MaxFret { get; }
    public int? PreferredFret { get; }
    public bool PreferOpen { get; }
    public TablatureSettings(GuitarConfig? guitar = null, int minFret = 0, int? maxFret = null,
        int? preferredFret = null, bool preferOpen = false)
    {
        Guitar = guitar ?? new GuitarConfig();
        if (minFret < 0 || minFret > Guitar.Frets || maxFret < 0 || maxFret > Guitar.Frets ||
            preferredFret < 0 || preferredFret > Guitar.Frets || maxFret is not null && minFret > maxFret)
            throw new ArgumentOutOfRangeException(nameof(minFret), "invalid fret range or preference");
        MinFret = minFret;
        MaxFret = maxFret;
        PreferredFret = preferredFret;
        PreferOpen = preferOpen;
    }
}

public readonly record struct TabEventRef(int TrackIndex, int EventIndex);
public readonly record struct TabPosition(int String, int Fret);
public sealed record TabSourceSpan(string Filename, int StartLine, int StartColumn, int EndLine, int EndColumn);
public sealed record TabConstraints(int? String = null, int? Fret = null, int? MinFret = null, int? MaxFret = null)
{
    public TabSourceSpan? Source { get; init; }
    public IReadOnlyList<TabSourceSpan> RelatedSources { get; init; } = Array.Empty<TabSourceSpan>();
    public bool Equals(TabConstraints? other) => other is not null && String == other.String && Fret == other.Fret &&
        MinFret == other.MinFret && MaxFret == other.MaxFret;
    public override int GetHashCode() => HashCode.Combine(String, Fret, MinFret, MaxFret);
}

public sealed record TabRelatedEvent(TabEventRef Reference, TabSourceSpan? Source = null, TabSourceSpan? NoteSource = null);
public sealed record TabDiagnostic(string Code, string Message, TabEventRef? Reference = null, TabSourceSpan? Source = null,
    IReadOnlyList<TabRelatedEvent>? Related = null, TabSourceSpan? NoteSource = null);

public sealed class TabException(string code, string message, TabEventRef? reference = null, Exception? inner = null,
    TabSourceSpan? source = null, IReadOnlyList<TabRelatedEvent>? related = null, TabSourceSpan? noteSource = null)
    : ArgumentException($"{code}: {message}", inner)
{
    public TabDiagnostic Diagnostic { get; } = new(code, message, reference, source, related, noteSource);
    public string Code { get; } = code;
    public TabEventRef? Reference { get; } = reference;
    public string Status => Code switch { "TAB_NO_SOLUTION" => "no_solution", "TAB_BUDGET_EXHAUSTED" => "budget_exhausted", _ => "invalid_input" };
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
    public bool Optimal { get; }
    public IReadOnlyList<TabDiagnostic> Diagnostics { get; }
    public IReadOnlyList<TabConstraints?>? Declarations { get; }
    public IReadOnlyList<TabConstraints?>? EffectiveConstraints { get; }
    public TabArrangement(int trackIndex, TablatureSettings settings, Rational duration,
        IEnumerable<Event> events, IEnumerable<TabPosition> positions, long cost, bool optimal = true,
        IEnumerable<TabDiagnostic>? diagnostics = null, IEnumerable<TabConstraints?>? declarations = null,
        IEnumerable<TabConstraints?>? effectiveConstraints = null)
    {
        TrackIndex = trackIndex; Settings = settings; Duration = duration;
        Events = Array.AsReadOnly(events.ToArray()); Positions = Array.AsReadOnly(positions.ToArray()); Cost = cost;
        Optimal = optimal; Diagnostics = Array.AsReadOnly((diagnostics ?? []).ToArray());
        Declarations = declarations is null ? null : Array.AsReadOnly(declarations.ToArray());
        EffectiveConstraints = effectiveConstraints is null ? null : Array.AsReadOnly(effectiveConstraints.ToArray());
    }
}
