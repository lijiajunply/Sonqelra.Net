using Sonqelra.Core;

namespace Sonqelra.Tablature;

public static class GuitarArranger
{
    public static IReadOnlyList<TabPosition> Candidates(int midi, GuitarConfig guitar) =>
        midi is < 0 or > 127 ? throw new ArgumentOutOfRangeException(nameof(midi), "Pitch outside MIDI range") : guitar.Tuning.Select((pitch, index) => new TabPosition(index + 1, midi - pitch - guitar.Capo))
            .Where(pos => pos.Fret >= 0 && pos.Fret <= guitar.Frets - guitar.Capo).ToArray();

    public static TabArrangement Arrange(Score score, int trackIndex = 0,
        IReadOnlyDictionary<TabEventRef, TabConstraints>? constraints = null,
        long maxExpansions = 100000, int? maxCandidates = null, int? maxStates = null)
    {
        var result = PolyphonicGuitarArranger.Arrange(score, trackIndex, constraints, maxExpansions, maxCandidates, maxStates);
        if (result.Arrangement is not null) return result.Arrangement;
        var diagnostic = result.Diagnostics[0];
        throw new TabException(diagnostic.Code, diagnostic.Message, diagnostic.Reference, source: diagnostic.Source,
            related: diagnostic.Related, noteSource: diagnostic.NoteSource);
    }

    public static void Validate(Score score, int index, TabArrangement result)
    {
        if (index < 0 || index >= score.Tracks.Count) throw new TabException("TAB_TRACK", "track index out of range");
        var track = score.Tracks[index];
        if (result.TrackIndex != index || result.Settings != track.Tablature || result.Duration != track.Music.Duration ||
            !result.Events.SequenceEqual(track.Music.IterEvents()) || result.Positions.Count != result.Events.Count)
            throw new TabException("TAB_STALE", "arrangement does not match track snapshot");
        var declared = GuitarAnnotations.Expand(track.Music, index);
        if (result.Declarations is null || result.Declarations.Count != result.Events.Count ||
            Enumerable.Range(0, result.Events.Count).Any(i =>
            {
                var old = result.Declarations[i];
                var current = declared.GetValueOrDefault(new TabEventRef(index, i));
                return old?.String != current?.String || old?.Fret != current?.Fret || old?.MinFret != current?.MinFret ||
                    old?.MaxFret != current?.MaxFret || (old is null) != (current is null);
            }))
            throw new TabException("TAB_STALE", "arrangement constraints do not match track snapshot");
        if (result.EffectiveConstraints is null || result.EffectiveConstraints.Count != result.Events.Count)
            throw new TabException("TAB_STALE", "arrangement has no effective constraint snapshot");
        IReadOnlyList<IReadOnlyList<NoteTechnique>> currentTechniques;
        IReadOnlyList<TabConnection> currentConnections;
        try { (currentTechniques, currentConnections) = GuitarTechniques.Expand(track.Music, index); }
        catch (TabException error)
        {
            var d = error.Diagnostic;
            throw new TabException("TAB_STALE", "arrangement techniques do not match track snapshot",
                d.Reference, error, d.Source, d.Related, d.NoteSource);
        }
        if (result.NoteTechniques.Count > 0)
        {
            if (result.NoteTechniques.Count != currentTechniques.Count ||
                !result.NoteTechniques.Zip(currentTechniques).All(pair => pair.First.SequenceEqual(pair.Second)))
                throw new TabException("TAB_STALE", "arrangement techniques do not match track snapshot");
        }
        else if (currentTechniques.Any(items => items.Count > 0))
            throw new TabException("TAB_STALE", "arrangement has no technique snapshot");
        if (result.Connections.Count > 0)
        {
            if (result.Connections.Count != currentConnections.Count ||
                !result.Connections.Zip(currentConnections).All(pair =>
                    pair.First.Kind == pair.Second.Kind && pair.First.FromRef == pair.Second.FromRef &&
                    pair.First.ToRef == pair.Second.ToRef && pair.First.Line == pair.Second.Line))
                throw new TabException("TAB_STALE", "arrangement connections do not match track snapshot");
        }
        else if (currentConnections.Count > 0)
            throw new TabException("TAB_STALE", "arrangement has no connection snapshot");
        var ordered = result.Events.Select((note, i) => (Note: note, Index: i)).OrderBy(x => x.Note.Start)
            .ThenBy(x => x.Note.Pitch.Midi).ThenBy(x => x.Index);
        var active = new List<(Rational End, int String)>();
        foreach (var (note, i) in ordered)
        {
            var reference = new TabEventRef(index, i);
            var position = result.Positions[i];
            if (note.Start < 0 || note.Duration <= 0 || note.Start + note.Duration > result.Duration)
                throw new TabException("TAB_EVENT", "event outside track duration", reference);
            var technique = result.NoteTechniques.Count > 0 ? result.NoteTechniques[i].FirstOrDefault() : null;
            if (technique is { Kind: "natural_harmonic" })
            {
                var interval = TechniqueCatalog.NaturalHarmonicIntervals[technique.Node!.Value];
                if (position.Fret != technique.Node ||
                    !result.Settings.Guitar.Tuning.Any(basePitch =>
                        basePitch + result.Settings.Guitar.Capo + interval == note.Pitch.Midi))
                    throw new TabException("TAB_TECHNIQUE", "harmonic position does not sound the notated pitch",
                        reference, source: technique.Source);
            }
            else if (!Candidates(note.Pitch.Midi, result.Settings.Guitar).Contains(position))
                throw new TabException("TAB_CONSTRAINT", "position does not match pitch or guitar", reference);
            if (technique is { Kind: "bend" })
            {
                var amount = technique.Target!.Value - note.Pitch.Midi;
                if (amount is < 1 or > TechniqueCatalog.MaxBendSemitones)
                    throw new TabException("TAB_TECHNIQUE", "bend amount is outside the supported range",
                        reference, source: technique.Source);
            }
            if (position.Fret < result.Settings.MinFret || (result.Settings.MaxFret is not null && position.Fret > result.Settings.MaxFret))
                throw new TabException("TAB_CONSTRAINT", "position violates the hard fret range", reference);
            declared.TryGetValue(reference, out var declaredConstraint);
            foreach (var constraint in new[] { declaredConstraint, result.EffectiveConstraints[i] })
                if (constraint is not null &&
                    ((constraint.String is not null && position.String != constraint.String) ||
                     (constraint.Fret is not null && position.Fret != constraint.Fret) ||
                     (constraint.MinFret is not null && position.Fret < constraint.MinFret) ||
                     (constraint.MaxFret is not null && position.Fret > constraint.MaxFret)))
                    throw new TabException("TAB_CONSTRAINT", "position does not satisfy declared constraint", reference, source: constraint.Source);
            active.RemoveAll(x => x.End <= note.Start);
            if (active.Any(x => x.String == position.String))
                throw new TabException("TAB_STRING_CONFLICT", "overlapping notes occupy the same string", reference);
            active.Add((note.Start + note.Duration, position.String));
        }
        foreach (var connection in result.Connections)
        {
            var fromIndex = connection.FromRef.EventIndex;
            var toIndex = connection.ToRef.EventIndex;
            if (fromIndex < 0 || fromIndex >= result.Events.Count || toIndex < 0 || toIndex >= result.Events.Count)
                throw new TabException("TAB_TECHNIQUE", "connection refers to an unknown event", connection.ToRef);
            var sourceEvent = result.Events[fromIndex];
            var targetEvent = result.Events[toIndex];
            if (sourceEvent.Start + sourceEvent.Duration != targetEvent.Start)
                throw new TabException("TAB_TECHNIQUE", "connection endpoints are not adjacent", connection.ToRef,
                    source: connection.Source);
            var actualFrom = result.Positions[fromIndex];
            var actualTo = result.Positions[toIndex];
            if (connection.FromPosition != actualFrom || connection.ToPosition != actualTo)
                throw new TabException("TAB_STALE", "connection snapshot does not match positions", connection.ToRef);
            if (actualFrom.String != actualTo.String ||
                connection.Kind == "hammer_on" && actualTo.Fret <= actualFrom.Fret ||
                connection.Kind == "pull_off" && actualTo.Fret >= actualFrom.Fret ||
                connection.Kind == "slide" && actualTo.Fret == actualFrom.Fret)
                throw new TabException("TAB_TECHNIQUE",
                    "connection does not satisfy its string and direction rule", connection.ToRef,
                    source: connection.Source);
        }
        if (!result.Events.SequenceEqual(track.Music.IterEvents()))
            throw new TabException("TAB_STALE", "track changed during validation");
    }
}
