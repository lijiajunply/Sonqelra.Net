namespace Sonqelra.Core;

/// <summary>Physical fret count and standard six-string tuning, highest string first.</summary>
public sealed record GuitarConfig
{
    public int Frets { get; }
    public int Capo { get; }
    private readonly int[] tuning;
    public IReadOnlyList<int> Tuning => Array.AsReadOnly(tuning);
    public GuitarConfig(int frets = 22, IEnumerable<int>? tuning = null, int capo = 0)
    {
        if (frets <= 0) throw new ArgumentOutOfRangeException(nameof(frets));
        if (capo < 0 || capo > frets) throw new ArgumentOutOfRangeException(nameof(capo));
        this.tuning = (tuning ?? new[] { 64, 59, 55, 50, 45, 40 }).ToArray();
        if (this.tuning.Length != 6 || this.tuning.Any(p => p < 0 || p > 127))
            throw new ArgumentException("tuning must contain six MIDI pitches", nameof(tuning));
        Frets = frets; Capo = capo;
    }
    public static GuitarConfig Standard(int frets = 22, int capo = 0) => new(frets, capo: capo);
    public static GuitarConfig DropD(int frets = 22, int capo = 0) => new(frets, new[] { 64, 59, 55, 50, 45, 38 }, capo);
    public bool Equals(GuitarConfig? other) => other is not null && Frets == other.Frets && Capo == other.Capo && tuning.SequenceEqual(other.tuning);
    public override int GetHashCode()
    {
        var hash = new HashCode(); hash.Add(Frets); hash.Add(Capo);
        foreach (var pitch in tuning) hash.Add(pitch);
        return hash.ToHashCode();
    }
}

public sealed record TablatureSettings
{
    public GuitarConfig Guitar { get; }
    public string Display { get; }
    public int MinFret { get; }
    public int? MaxFret { get; }
    public int? PreferredFret { get; }
    public bool PreferOpen { get; }
    public int ShiftCost { get; }
    public TablatureSettings(GuitarConfig? guitar = null, int minFret = 0, int? maxFret = null,
        int? preferredFret = null, bool preferOpen = false, string display = "tab", int shiftCost = 2)
    {
        Guitar = guitar ?? new GuitarConfig();
        if (display is not ("tab" or "standard" or "standard_and_tab"))
            throw new ArgumentException("unsupported tablature display", nameof(display));
        Display = display;
        if (shiftCost < 0) throw new ArgumentOutOfRangeException(nameof(shiftCost));
        ShiftCost = shiftCost;
        if (minFret < 0 || minFret > Guitar.Frets - Guitar.Capo || maxFret < 0 || maxFret > Guitar.Frets - Guitar.Capo ||
            preferredFret < 0 || preferredFret > Guitar.Frets - Guitar.Capo || maxFret is not null && minFret > maxFret)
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
