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

public sealed record TechniqueSupport(string Technique, string Label, string Model, string MusicXml, string Import,
    string Midi);

public static class TechniqueCatalog
{
    // Node -> sounding interval above the open string, in semitones.
    public static readonly IReadOnlyDictionary<int, int> NaturalHarmonicIntervals =
        new Dictionary<int, int> { [12] = 12, [7] = 19, [5] = 24, [4] = 28, [3] = 31 };
    public static readonly IReadOnlySet<string> NoteKinds = new HashSet<string> { "bend", "natural_harmonic", "palm_mute" };
    public static readonly IReadOnlySet<string> ConnectionKinds = new HashSet<string> { "hammer_on", "pull_off", "slide" };
    public const int MaxBendSemitones = 12;

    // Machine-readable matrix shared with the Python implementation.
    public static readonly IReadOnlyList<TechniqueSupport> Support =
    [
        new("hammer_on", "hammer-on", "yes", "yes", "yes", "approximate"),
        new("pull_off", "pull-off", "yes", "yes", "yes", "approximate"),
        new("slide", "slide", "yes", "yes", "yes", "approximate"),
        new("bend", "bend", "yes", "yes", "yes", "yes"),
        new("natural_harmonic", "natural harmonic", "yes", "yes", "yes", "approximate"),
        new("palm_mute", "palm mute", "yes", "yes", "yes", "approximate"),
        new("artificial_harmonic", "artificial harmonic", "listed", "unsupported", "unsupported", "unsupported")
    ];
}

/// <summary>A performance technique attached to exactly one notated event.</summary>
public sealed record NoteTechnique
{
    public string Kind { get; }
    public int? Target { get; }
    public int? Node { get; }
    public bool Release { get; }
    public TabSourceSpan? Source { get; }

    public NoteTechnique(string kind, int? target = null, int? node = null, bool release = false,
        TabSourceSpan? source = null)
    {
        if (!TechniqueCatalog.NoteKinds.Contains(kind))
            throw new TabException("TAB_TECHNIQUE", $"unsupported note technique {kind}", source: source);
        if (kind == "bend")
        {
            if (target is < 0 or > 127)
                throw new TabException("TAB_TECHNIQUE", "bend target must be a MIDI pitch", source: source);
            if (node is not null)
                throw new TabException("TAB_TECHNIQUE", "bend cannot carry a harmonic node", source: source);
        }
        else if (kind == "natural_harmonic")
        {
            if (node is null || !TechniqueCatalog.NaturalHarmonicIntervals.ContainsKey(node.Value))
                throw new TabException("TAB_TECHNIQUE",
                    $"natural harmonic node must be one of {string.Join(", ", TechniqueCatalog.NaturalHarmonicIntervals.Keys.OrderDescending())}",
                    source: source);
            if (target is not null || release)
                throw new TabException("TAB_TECHNIQUE", "harmonic cannot carry bend parameters", source: source);
        }
        else if (target is not null || node is not null || release)
            throw new TabException("TAB_TECHNIQUE", "palm mute takes no parameters", source: source);
        Kind = kind; Target = target; Node = node; Release = release; Source = source;
    }

    public string Text => Kind switch
    {
        "bend" => $"bend to {Target}" + (Release ? " (release)" : ""),
        "natural_harmonic" => $"natural harmonic at node {Node}",
        _ => "palm mute"
    };

    public NoteTechnique Shifted(int semitones)
    {
        if (Kind != "bend" || semitones == 0) return this;
        var target = Target + semitones;
        if (target is < 0 or > 127)
            throw new TabException("TAB_TECHNIQUE", "transposed bend target leaves the MIDI range", source: Source);
        return new NoteTechnique("bend", target, release: Release, source: Source);
    }

    public bool Equals(NoteTechnique? other) => other is not null && Kind == other.Kind && Target == other.Target &&
                                                Node == other.Node && Release == other.Release;
    public override int GetHashCode() => HashCode.Combine(Kind, Target, Node, Release);
}

/// <summary>An unresolved connection between two event references.</summary>
public sealed record TabConnection
{
    public string Kind { get; }
    public TabEventRef FromRef { get; }
    public TabEventRef ToRef { get; }
    public string Line { get; }
    public TabSourceSpan? Source { get; }
    public IReadOnlyList<TabSourceSpan> RelatedSources { get; }

    public TabConnection(string kind, TabEventRef fromRef, TabEventRef toRef, string line = "solid",
        TabSourceSpan? source = null, IEnumerable<TabSourceSpan>? relatedSources = null)
    {
        if (!TechniqueCatalog.ConnectionKinds.Contains(kind))
            throw new TabException("TAB_TECHNIQUE", $"unsupported connection technique {kind}", source: source);
        if (fromRef.TrackIndex != toRef.TrackIndex)
            throw new TabException("TAB_TECHNIQUE", "connection endpoints must belong to one track", source: source);
        if (fromRef == toRef)
            throw new TabException("TAB_TECHNIQUE", "connection endpoints must be distinct notes", source: source);
        if (line is not ("solid" or "dashed"))
            throw new TabException("TAB_TECHNIQUE", "slide line must be solid or dashed", source: source);
        Kind = kind; FromRef = fromRef; ToRef = toRef; Line = line; Source = source;
        RelatedSources = Array.AsReadOnly((relatedSources ?? []).ToArray());
    }

    public string Label => Kind switch { "hammer_on" => "hammer-on", "pull_off" => "pull-off", _ => "slide" };

    public bool Equals(TabConnection? other) => other is not null && Kind == other.Kind && FromRef == other.FromRef &&
                                                ToRef == other.ToRef && Line == other.Line;
    public override int GetHashCode() => HashCode.Combine(Kind, FromRef, ToRef, Line);
}

/// <summary>A connection resolved to concrete tab positions.</summary>
public sealed record TabConnectionState
{
    public string Kind { get; }
    public TabEventRef FromRef { get; }
    public TabEventRef ToRef { get; }
    public TabPosition FromPosition { get; }
    public TabPosition ToPosition { get; }
    public string Line { get; }
    public TabSourceSpan? Source { get; }

    public TabConnectionState(string kind, TabEventRef fromRef, TabEventRef toRef, TabPosition fromPosition,
        TabPosition toPosition, string line = "solid", TabSourceSpan? source = null)
    {
        if (fromPosition.String != toPosition.String)
            throw new TabException("TAB_TECHNIQUE", "connection endpoints must stay on one string", toRef, source: source);
        if (kind == "hammer_on" && toPosition.Fret <= fromPosition.Fret)
            throw new TabException("TAB_TECHNIQUE", "hammer-on must move to a higher fret", toRef, source: source);
        if (kind == "pull_off" && toPosition.Fret >= fromPosition.Fret)
            throw new TabException("TAB_TECHNIQUE", "pull-off must move to a lower fret", toRef, source: source);
        if (kind == "slide" && toPosition.Fret == fromPosition.Fret)
            throw new TabException("TAB_TECHNIQUE", "slide endpoints must use different frets", toRef, source: source);
        Kind = kind; FromRef = fromRef; ToRef = toRef; FromPosition = fromPosition; ToPosition = toPosition;
        Line = line; Source = source;
    }

    public bool Equals(TabConnectionState? other) => other is not null && Kind == other.Kind && FromRef == other.FromRef &&
                                                     ToRef == other.ToRef && FromPosition == other.FromPosition &&
                                                     ToPosition == other.ToPosition && Line == other.Line;
    public override int GetHashCode() => HashCode.Combine(Kind, FromRef, ToRef, FromPosition, ToPosition, Line);
}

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
    public IReadOnlyList<IReadOnlyList<NoteTechnique>> NoteTechniques { get; }
    public IReadOnlyList<TabConnectionState> Connections { get; }
    public TabArrangement(int trackIndex, TablatureSettings settings, Rational duration,
        IEnumerable<Event> events, IEnumerable<TabPosition> positions, long cost, bool optimal = true,
        IEnumerable<TabDiagnostic>? diagnostics = null, IEnumerable<TabConstraints?>? declarations = null,
        IEnumerable<TabConstraints?>? effectiveConstraints = null,
        IEnumerable<IReadOnlyList<NoteTechnique>>? noteTechniques = null,
        IEnumerable<TabConnectionState>? connections = null)
    {
        TrackIndex = trackIndex; Settings = settings; Duration = duration;
        Events = Array.AsReadOnly(events.ToArray()); Positions = Array.AsReadOnly(positions.ToArray()); Cost = cost;
        Optimal = optimal; Diagnostics = Array.AsReadOnly((diagnostics ?? []).ToArray());
        Declarations = declarations is null ? null : Array.AsReadOnly(declarations.ToArray());
        EffectiveConstraints = effectiveConstraints is null ? null : Array.AsReadOnly(effectiveConstraints.ToArray());
        NoteTechniques = Array.AsReadOnly((noteTechniques ?? []).Select(items => (IReadOnlyList<NoteTechnique>)
            Array.AsReadOnly((items ?? Array.Empty<NoteTechnique>()).ToArray())).ToArray());
        Connections = Array.AsReadOnly((connections ?? []).ToArray());
    }
}
