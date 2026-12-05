using Sonqelra.Core;

namespace Sonqelra.Tablature;

public static class GuitarArranger
{
    private sealed record Path(long Cost, TabPosition[] Positions);
    private static int Compare(Path a, Path b)
    {
        var cost = a.Cost.CompareTo(b.Cost);
        if (cost != 0) return cost;
        for (var i = 0; i < a.Positions.Length; i++)
        {
            var c = a.Positions[i].String.CompareTo(b.Positions[i].String);
            if (c != 0) return c;
            c = a.Positions[i].Fret.CompareTo(b.Positions[i].Fret);
            if (c != 0) return c;
        }
        return 0;
    }

    public static IReadOnlyList<TabPosition> Candidates(int midi, GuitarConfig guitar) =>
        midi is < 0 or > 127 ? throw new ArgumentOutOfRangeException(nameof(midi), "Pitch outside MIDI range") : guitar.Tuning.Select((pitch, index) => new TabPosition(index + 1, midi - pitch))
            .Where(pos => pos.Fret >= 0 && pos.Fret <= guitar.Frets).ToArray();

    public static TabArrangement Arrange(Score score, int trackIndex = 0,
        IReadOnlyDictionary<TabEventRef, TabConstraints>? constraints = null)
    {
        if (trackIndex < 0 || trackIndex >= score.Tracks.Count) throw new TabException("TAB_TRACK", "track index out of range");
        var track = score.Tracks[trackIndex];
        var settings = track.Tablature ?? throw new TabException("TAB_SETTINGS", "track has no tablature settings");
        if (track.Music.Duration < 0) throw new TabException("TAB_EVENT", "negative track duration");
        var events = track.Music.IterEvents().ToArray();
        for (int i = 0; i < events.Length; i++)
        {
            try { _ = events[i].Pitch.Midi; }
            catch (ArgumentException e) { throw new TabException("TAB_PITCH", e.Message, new(trackIndex, i), e); }
        }
        if (constraints is not null)
            foreach (var reference in constraints.Keys)
                if (reference.TrackIndex != trackIndex || reference.EventIndex < 0 || reference.EventIndex >= events.Length)
                    throw new TabException("TAB_REFERENCE", "constraint refers to an unknown event", reference);
        var ordered = events.Select((e, i) => (Event: e, Index: i)).OrderBy(x => x.Event.Start)
            .ThenBy(x => x.Event.Pitch.Midi).ThenBy(x => x.Index).ToArray();
        var paths = new Dictionary<TabPosition, Path>();
        Rational previousEnd = 0;
        foreach (var (note, index) in ordered)
        {
            var reference = new TabEventRef(trackIndex, index);
            if (note.Start < 0 || note.Duration <= 0 || note.Start + note.Duration > track.Music.Duration)
                throw new TabException("TAB_EVENT", "event outside track duration", reference);
            if (note.Start < previousEnd) throw new TabException("TAB_OVERLAP", "overlapping notes are not supported", reference);
            var choices = Candidates(note.Pitch.Midi, settings.Guitar);
            if (choices.Count == 0) throw new TabException("TAB_RANGE", "pitch outside guitar range", reference);
            if (constraints is not null && constraints.TryGetValue(reference, out var constraint))
            {
                if (constraint.Fret is not null && constraint.String is null)
                    throw new TabException("TAB_CONSTRAINT", "fret requires a string", reference);
                choices = choices.Where(p => (constraint.String is null || p.String == constraint.String) &&
                    (constraint.Fret is null || p.Fret == constraint.Fret)).ToArray();
                if (choices.Count == 0) throw new TabException("TAB_CONSTRAINT", "position does not match pitch or guitar", reference);
            }
            var next = new Dictionary<TabPosition, Path>();
            foreach (var pos in choices)
            {
                Path? best = null;
                if (paths.Count == 0) best = new(pos.Fret, [pos]);
                else foreach (var (old, path) in paths)
                {
                    var movement = note.Start > previousEnd ? 0 : 2 * Math.Abs(pos.Fret - old.Fret) + Math.Abs(pos.String - old.String);
                    var candidate = new Path(path.Cost + pos.Fret + movement, [..path.Positions, pos]);
                    if (best is null || Compare(candidate, best) < 0) best = candidate;
                }
                next.Add(pos, best!);
            }
            paths = next;
            previousEnd = note.Start + note.Duration;
        }
        Path? result = null;
        foreach (var p in paths.Values) if (result is null || Compare(p, result) < 0) result = p;
        var positions = new TabPosition[events.Length];
        for (var i = 0; i < ordered.Length; i++) positions[ordered[i].Index] = result!.Positions[i];
        return new(trackIndex, settings, track.Music.Duration, events, positions, result?.Cost ?? 0);
    }

    public static void Validate(Score score, int index, TabArrangement result)
    {
        if (index < 0 || index >= score.Tracks.Count) throw new TabException("TAB_TRACK", "track index out of range");
        var track = score.Tracks[index];
        if (result.TrackIndex != index || result.Settings != track.Tablature || result.Duration != track.Music.Duration ||
            !result.Events.SequenceEqual(track.Music.IterEvents()) || result.Positions.Count != result.Events.Count)
            throw new TabException("TAB_STALE", "arrangement does not match track snapshot");
        var locks = result.Positions.Select((p, i) => (p, i)).ToDictionary(x => new TabEventRef(index, x.i),
            x => new TabConstraints(x.p.String, x.p.Fret));
        var checkedResult = Arrange(score, index, locks);
        if (!checkedResult.Events.SequenceEqual(result.Events) || checkedResult.Duration != result.Duration || checkedResult.Settings != result.Settings)
            throw new TabException("TAB_STALE", "track changed during validation");
    }
}
