using Sonqelra.Core;

namespace Sonqelra.Tablature;

/// <summary>Attach one performance technique without changing the note stream.</summary>
public sealed class TechniqueMusic : Music
{
    public Music Source { get; }
    public NoteTechnique Technique { get; }

    public TechniqueMusic(Music source, NoteTechnique technique)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(technique);
        var count = source.IterEvents().Count();
        if (technique.Kind == "palm_mute")
        {
            if (count == 0)
                throw new TabException("TAB_TECHNIQUE", "palm mute requires at least one note", source: technique.Source);
        }
        else if (count != 1)
            throw new TabException("TAB_TECHNIQUE", $"{technique.Kind} requires exactly one note, got {count}",
                source: technique.Source);
        Source = source;
        Technique = technique;
    }

    public override Rational Duration => Source.Duration;
    public override IEnumerable<Event> IterEvents() => Source.IterEvents();
}

/// <summary>A hammer-on, pull-off or slide whose source is the left fragment.</summary>
public sealed class ConnectionMusic : Music
{
    public string Kind { get; }
    public Music Left { get; }
    public Music Right { get; }
    public string Line { get; }
    public TabSourceSpan? Source { get; }

    public ConnectionMusic(string kind, Music left, Music right, string line = "solid", TabSourceSpan? source = null)
    {
        if (kind is not ("hammer_on" or "pull_off" or "slide"))
            throw new TabException("TAB_TECHNIQUE", $"unsupported connection {kind}", source: source);
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (line is not ("solid" or "dashed"))
            throw new TabException("TAB_TECHNIQUE", "slide line must be solid or dashed", source: source);
        var leftEvents = left.IterEvents().ToArray();
        var rightEvents = right.IterEvents().ToArray();
        if (leftEvents.Length == 0 || rightEvents.Length == 0)
            throw new TabException("TAB_TECHNIQUE", $"{kind} requires notes on both sides", source: source);
        var last = leftEvents.OrderBy(e => e.Start).ThenBy(e => e.Pitch.Midi).Last();
        var first = rightEvents.OrderBy(e => e.Start).ThenBy(e => e.Pitch.Midi).First();
        if (left.Duration + first.Start != last.Start + last.Duration)
            throw new TabException("TAB_TECHNIQUE", $"{kind} endpoints must be adjacent", source: source);
        Kind = kind; Left = left; Right = right; Line = line; Source = source;
    }

    public override Rational Duration => Left.Duration + Right.Duration;

    public override IEnumerable<Event> IterEvents()
    {
        foreach (var e in Left.IterEvents()) yield return e;
        foreach (var e in Right.IterEvents()) yield return e.Shifted(Left.Duration);
    }
}

/// <summary>Techniques addressed by occurrence index, used by MusicXML imports.</summary>
public sealed class IndexedTechniquesMusic : Music
{
    public Music Source { get; }
    public IReadOnlyList<IReadOnlyList<NoteTechnique>> NoteTechniques { get; }
    public IReadOnlyList<TabConnection> Connections { get; }

    public IndexedTechniquesMusic(Music source, IEnumerable<IEnumerable<NoteTechnique>> noteTechniques,
        IEnumerable<TabConnection>? connections = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        Source = source;
        NoteTechniques = Array.AsReadOnly(noteTechniques.Select(items =>
            (IReadOnlyList<NoteTechnique>)Array.AsReadOnly(items.ToArray())).ToArray());
        Connections = Array.AsReadOnly((connections ?? []).ToArray());
        var events = source.IterEvents().ToArray();
        if (NoteTechniques.Count != events.Length)
            throw new TabException("TAB_TECHNIQUE",
                $"expected {events.Length} per-note technique slots, got {NoteTechniques.Count}",
                source: NoteTechniques.SelectMany(items => items).Select(item => item.Source).FirstOrDefault());
        foreach (var reference in Connections.SelectMany(c => new[] { c.FromRef, c.ToRef }))
            if (reference.EventIndex < 0 || reference.EventIndex >= events.Length)
                throw new TabException("TAB_TECHNIQUE", "technique refers to an unknown event", reference);
    }

    public override Rational Duration => Source.Duration;
    public override IEnumerable<Event> IterEvents() => Source.IterEvents();
}

public static class GuitarTechniques
{
    public static ConnectionMusic HammerOn(Music left, Music right, TabSourceSpan? source = null) =>
        new("hammer_on", left, right, source: source);

    public static ConnectionMusic PullOff(Music left, Music right, TabSourceSpan? source = null) =>
        new("pull_off", left, right, source: source);

    public static ConnectionMusic Slide(Music left, Music right, string line = "solid", TabSourceSpan? source = null) =>
        new("slide", left, right, line, source);

    public static TechniqueMusic Bend(Music music, int target, bool release = false, TabSourceSpan? source = null) =>
        new(music, new NoteTechnique("bend", target, release: release, source: source));

    public static TechniqueMusic Harmonic(Music music, int node, TabSourceSpan? source = null) =>
        new(music, new NoteTechnique("natural_harmonic", node: node, source: source));

    public static TechniqueMusic Mute(Music music, TabSourceSpan? source = null) =>
        new(music, new NoteTechnique("palm_mute", source: source));

    private sealed class Collector
    {
        public readonly List<Rational> Starts = [];
        public readonly List<int> Mids = [];
        public readonly List<List<NoteTechnique>> Notes = [];
        public readonly List<TabConnection> Connections = [];

        public void AddEvent(Event e)
        {
            Starts.Add(e.Start);
            Mids.Add(e.Pitch.Midi);
            Notes.Add([]);
        }

        public void AddNote(int index, NoteTechnique technique)
        {
            if (Notes[index].Count > 0)
                throw new TabException("TAB_TECHNIQUE", $"note already has a {Notes[index][0].Kind} technique",
                    new TabEventRef(0, index), source: technique.Source);
            Notes[index].Add(technique);
        }
    }

    private static void Collect(Music music, Collector collector, int transpose)
    {
        switch (music)
        {
            case TechniqueMusic decorated:
            {
                var start = collector.Notes.Count;
                Collect(decorated.Source, collector, transpose);
                var count = collector.Notes.Count - start;
                var technique = decorated.Technique.Shifted(transpose);
                if (technique.Kind == "palm_mute")
                {
                    if (count == 0)
                        throw new TabException("TAB_TECHNIQUE", "palm mute requires at least one note", source: technique.Source);
                    for (var index = start; index < collector.Notes.Count; index++)
                        collector.AddNote(index, technique);
                }
                else
                {
                    if (count != 1)
                        throw new TabException("TAB_TECHNIQUE", $"{technique.Kind} requires exactly one note, got {count}",
                            source: technique.Source);
                    collector.AddNote(start, technique);
                }

                break;
            }
            case ConnectionMusic connection:
            {
                var leftStart = collector.Notes.Count;
                Collect(connection.Left, collector, transpose);
                var leftEnd = collector.Notes.Count;
                Collect(connection.Right, collector, transpose);
                var rightEnd = collector.Notes.Count;
                if (leftEnd == leftStart || rightEnd == leftEnd)
                    throw new TabException("TAB_TECHNIQUE", $"{connection.Kind} requires notes on both sides",
                        source: connection.Source);
                var fromIndex = Enumerable.Range(leftStart, leftEnd - leftStart)
                    .OrderBy(i => collector.Starts[i]).ThenBy(i => collector.Mids[i]).ThenBy(i => i).Last();
                var toIndex = Enumerable.Range(leftEnd, rightEnd - leftEnd)
                    .OrderBy(i => collector.Starts[i]).ThenBy(i => collector.Mids[i]).ThenBy(i => i).First();
                collector.Connections.Add(new TabConnection(connection.Kind, new TabEventRef(0, fromIndex),
                    new TabEventRef(0, toIndex), connection.Line, connection.Source));
                break;
            }
            case IndexedTechniquesMusic indexed:
            {
                var start = collector.Notes.Count;
                foreach (var e in indexed.Source.IterEvents()) collector.AddEvent(e);
                for (var offset = 0; offset < indexed.NoteTechniques.Count; offset++)
                    foreach (var technique in indexed.NoteTechniques[offset])
                        collector.AddNote(start + offset, technique.Shifted(transpose));
                foreach (var connection in indexed.Connections)
                    collector.Connections.Add(new TabConnection(connection.Kind,
                        new TabEventRef(0, start + connection.FromRef.EventIndex),
                        new TabEventRef(0, start + connection.ToRef.EventIndex), connection.Line,
                        connection.Source, connection.RelatedSources));
                break;
            }
            case ConstrainedMusic constrained:
                Collect(constrained.Source, collector, transpose);
                break;
            case UnconstrainedMusic unconstrained:
                Collect(unconstrained.Source, collector, transpose);
                break;
            case SourcedMusic sourced:
                Collect(sourced.Source, collector, transpose);
                break;
            case Sequence sequence:
                foreach (var child in sequence.Children) Collect(child, collector, transpose);
                break;
            case Sonqelra.Core.Parallel parallel:
                foreach (var child in parallel.Children) Collect(child, collector, transpose);
                break;
            case Repeat repeat:
                for (var i = 0; i < repeat.Count; i++) Collect(repeat.Source, collector, transpose);
                break;
            case Transpose transposed:
                Collect(transposed.Source, collector, transpose + transposed.Semitones);
                break;
            default:
                foreach (var e in music.IterEvents()) collector.AddEvent(e);
                break;
        }
    }

    private static TabException Rebase(TabException error, int trackIndex)
    {
        var d = error.Diagnostic;
        var reference = d.Reference is { } r && r.TrackIndex != trackIndex
            ? new TabEventRef(trackIndex, r.EventIndex)
            : d.Reference;
        var related = d.Related?.Select(item => new TabRelatedEvent(new TabEventRef(trackIndex, item.Reference.EventIndex),
            item.Source, item.NoteSource)).ToArray();
        return new TabException(d.Code, d.Message, reference, error, d.Source, related, d.NoteSource);
    }

    /// <summary>Return per-event techniques and cross-note connections using IterEvents order.</summary>
    public static (IReadOnlyList<IReadOnlyList<NoteTechnique>> NoteTechniques,
        IReadOnlyList<TabConnection> Connections) Expand(Music music, int trackIndex = 0)
    {
        var collector = new Collector();
        try
        {
            Collect(music, collector, 0);
        }
        catch (TabException error)
        {
            throw Rebase(error, trackIndex);
        }

        var notes = Array.AsReadOnly(collector.Notes.Select(items =>
            (IReadOnlyList<NoteTechnique>)Array.AsReadOnly(items.ToArray())).ToArray());
        var connections = Array.AsReadOnly(collector.Connections.Select(connection => new TabConnection(
            connection.Kind, new TabEventRef(trackIndex, connection.FromRef.EventIndex),
            new TabEventRef(trackIndex, connection.ToRef.EventIndex), connection.Line, connection.Source,
            connection.RelatedSources)).ToArray());
        return (notes, connections);
    }
}
