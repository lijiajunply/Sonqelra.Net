using Sonqelra.Core;

namespace Sonqelra.Tablature;

/// <summary>Result of a deterministic, expansion-budgeted polyphonic search.</summary>
public sealed record TabSearchResult(string Status, TabArrangement? Arrangement, bool Optimal, long Expansions,
    long Candidates, long PrunedCandidates, long PrunedStates, IReadOnlyList<TabDiagnostic> Diagnostics,
    long StatesGenerated, int PeakStates);

public static class PolyphonicGuitarArranger
{
    private sealed record State((int Step, TabPosition Position)[] Active, TabPosition? Previous,
                                long Cost, TabPosition[] Path, (int Target, TabPosition Position)[] Pending);

    private sealed class StateOrder : IComparer<State>
    {
        public int Compare(State? a, State? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return -1;
            if (b is null) return 1;
            var c = a.Cost.CompareTo(b.Cost);
            if (c != 0) return c;
            for (var i = 0; i < Math.Min(a.Path.Length, b.Path.Length); i++)
            {
                c = a.Path[i].String.CompareTo(b.Path[i].String);
                if (c != 0) return c;
                c = a.Path[i].Fret.CompareTo(b.Path[i].Fret);
                if (c != 0) return c;
            }
            return a.Path.Length.CompareTo(b.Path.Length);
        }
    }

    private static readonly StateOrder Order = new();

    // Active event indices and positions, the previous attack, and unresolved
    // connection-source positions determine future costs.
    private static string Key(State state) =>
        string.Join(';', state.Active.Select(x => $"{x.Step},{x.Position.String},{x.Position.Fret}")) +
        $"|{state.Previous?.String},{state.Previous?.Fret}|" +
        string.Join(';', state.Pending.OrderBy(x => x.Target)
            .Select(x => $"{x.Target},{x.Position.String},{x.Position.Fret}"));

    private static bool ConnectionOk(string kind, TabPosition source, TabPosition target) =>
        source.String == target.String &&
        (kind == "hammer_on" && target.Fret > source.Fret ||
         kind == "pull_off" && target.Fret < source.Fret ||
         kind == "slide" && target.Fret != source.Fret);

    private static TabException Rebase(TabException error,
        IReadOnlyDictionary<TabEventRef, TabSourceSpan> sources, TabSourceSpan? primarySource = null)
    {
        var d = error.Diagnostic;
        var related = d.Related?.Select(item => item with { NoteSource = sources.GetValueOrDefault(item.Reference) })
            .ToArray();
        return new TabException(d.Code, d.Message, d.Reference, error, primarySource ?? d.Source, related,
            d.Reference is { } reference ? sources.GetValueOrDefault(reference) : null);
    }

    public static TabSearchResult Arrange(Score score, int trackIndex = 0,
        IReadOnlyDictionary<TabEventRef, TabConstraints>? constraints = null, long maxExpansions = 100000,
        int? maxCandidates = null, int? maxStates = null)
    {
        if (maxExpansions < 0) throw new ArgumentOutOfRangeException(nameof(maxExpansions));
        if (maxCandidates is < 0) throw new ArgumentOutOfRangeException(nameof(maxCandidates));
        if (maxStates is < 0) throw new ArgumentOutOfRangeException(nameof(maxStates));
        if (trackIndex < 0 || trackIndex >= score.Tracks.Count) throw new TabException("TAB_TRACK", "track index out of range");
        var track = score.Tracks[trackIndex];
        var settings = track.Tablature ?? throw new TabException("TAB_SETTINGS", "track has no tablature settings");
        if (track.Music.Duration < 0) throw new TabException("TAB_EVENT", "negative track duration");
        var events = track.Music.IterEvents().ToArray();
        for (var i = 0; i < events.Length; i++)
            try { _ = events[i].Pitch.Midi; }
            catch (ArgumentException e) { throw new TabException("TAB_PITCH", e.Message, new(trackIndex, i), e); }
        var sources = GuitarAnnotations.Sources(track.Music, trackIndex);
        IReadOnlyDictionary<TabEventRef, TabConstraints> musicDeclared;
        try { musicDeclared = GuitarAnnotations.Expand(track.Music, trackIndex); }
        catch (TabException error) { throw Rebase(error, sources); }
        var declared = musicDeclared.ToDictionary();
        foreach (var (reference, constraint) in declared) GuitarAnnotations.Validate(constraint, reference);
        if (constraints is not null)
            foreach (var (reference, constraint) in constraints)
            {
                if (reference.TrackIndex != trackIndex || reference.EventIndex < 0 || reference.EventIndex >= events.Length)
                    throw new TabException("TAB_REFERENCE", "constraint refers to an unknown event", reference);
                GuitarAnnotations.Validate(constraint, reference);
                declared.TryGetValue(reference, out var previous);
                try { declared[reference] = GuitarAnnotations.Merge(previous, constraint, reference)!; }
                catch (TabException error)
                {
                    var d = error.Diagnostic;
                    var related = d.Related?.Select(r => r with { NoteSource = sources.GetValueOrDefault(r.Reference) }).ToArray();
                    throw new TabException(d.Code, d.Message, d.Reference, error, d.Source ?? sources.GetValueOrDefault(reference), related,
                        sources.GetValueOrDefault(reference));
                }
            }
        IReadOnlyList<IReadOnlyList<NoteTechnique>> noteTechniques;
        IReadOnlyList<TabConnection> connections;
        try { (noteTechniques, connections) = GuitarTechniques.Expand(track.Music, trackIndex); }
        catch (TabException error) { throw Rebase(error, sources); }
        if (noteTechniques.Count != events.Length)
            throw new TabException("TAB_TECHNIQUE", "technique snapshot does not match the event stream");
        for (var index = 0; index < events.Length; index++)
        {
            var reference = new TabEventRef(trackIndex, index);
            foreach (var technique in noteTechniques[index])
            {
                if (technique.Kind == "bend")
                {
                    var semitones = technique.Target!.Value - events[index].Pitch.Midi;
                    if (semitones <= 0)
                        throw new TabException("TAB_TECHNIQUE", "bend target must be above the notated pitch", reference,
                            source: technique.Source, noteSource: sources.GetValueOrDefault(reference));
                    if (semitones > TechniqueCatalog.MaxBendSemitones)
                        throw new TabException("TAB_TECHNIQUE",
                            $"bend amount {semitones} exceeds the supported {TechniqueCatalog.MaxBendSemitones} semitones",
                            reference, source: technique.Source, noteSource: sources.GetValueOrDefault(reference));
                }
                else if (technique.Kind == "natural_harmonic")
                {
                    var interval = TechniqueCatalog.NaturalHarmonicIntervals[technique.Node!.Value];
                    if (!settings.Guitar.Tuning.Any(basePitch => basePitch + settings.Guitar.Capo + interval == events[index].Pitch.Midi))
                        throw new TabException("TAB_TECHNIQUE",
                            "harmonic node cannot sound the notated pitch on this guitar", reference,
                            source: technique.Source, noteSource: sources.GetValueOrDefault(reference));
                }
            }
        }
        var incoming = new Dictionary<int, TabConnection>();
        var outgoing = new Dictionary<int, TabConnection>();
        foreach (var connection in connections)
        {
            foreach (var reference in new[] { connection.FromRef, connection.ToRef })
                if (reference.TrackIndex != trackIndex || reference.EventIndex < 0 ||
                    reference.EventIndex >= events.Length)
                    throw new TabException("TAB_TECHNIQUE", "connection refers to an unknown event", reference,
                        source: connection.Source);
            if (incoming.ContainsKey(connection.ToRef.EventIndex) ||
                outgoing.ContainsKey(connection.FromRef.EventIndex))
                throw new TabException("TAB_TECHNIQUE", "at most one connection may enter or leave a note",
                    connection.ToRef, source: connection.Source);
            var sourceEvent = events[connection.FromRef.EventIndex];
            var targetEvent = events[connection.ToRef.EventIndex];
            if (sourceEvent.Start + sourceEvent.Duration != targetEvent.Start)
                throw new TabException("TAB_TECHNIQUE", $"{connection.Label} endpoints must be adjacent",
                    connection.ToRef, source: connection.Source,
                    related: [new TabRelatedEvent(connection.FromRef, connection.Source,
                        sources.GetValueOrDefault(connection.FromRef))],
                    noteSource: sources.GetValueOrDefault(connection.ToRef));
            incoming[connection.ToRef.EventIndex] = connection;
            outgoing[connection.FromRef.EventIndex] = connection;
        }
        var ordered = events.Select((e, i) => (Event: e, Index: i)).OrderBy(x => x.Event.Start)
            .ThenBy(x => x.Event.Pitch.Midi).ThenBy(x => x.Index).ToArray();
        var choices = new List<IReadOnlyList<TabPosition>>();
        var available = new List<IReadOnlyList<TabPosition>>();
        long candidateCount = 0, prunedCandidates = 0, prunedStates = 0;
        var stepOf = ordered.Select((pair, step) => (pair.Index, Step: step))
            .ToDictionary(x => x.Index, x => x.Step);
        foreach (var (note, index) in ordered)
        {
            var reference = new TabEventRef(trackIndex, index);
            if (note.Start < 0 || note.Duration <= 0 || note.Start + note.Duration > track.Music.Duration)
                throw new TabException("TAB_EVENT", "event outside track duration", reference);
            var technique = noteTechniques[index].FirstOrDefault();
            IReadOnlyList<TabPosition> options;
            if (technique is { Kind: "natural_harmonic" })
            {
                var interval = TechniqueCatalog.NaturalHarmonicIntervals[technique.Node!.Value];
                options = settings.Guitar.Tuning.Select((basePitch, stringIndex) => (basePitch, stringIndex))
                    .Where(item => item.basePitch + settings.Guitar.Capo + interval == note.Pitch.Midi &&
                                   technique.Node.Value <= settings.Guitar.Frets - settings.Guitar.Capo)
                    .Select(item => new TabPosition(item.stringIndex + 1, technique.Node.Value)).ToArray();
            }
            else
            {
                try { options = GuitarArranger.Candidates(note.Pitch.Midi, settings.Guitar); }
                catch (ArgumentException exc) { throw new TabException("TAB_PITCH", exc.Message, reference, exc); }
            }
            if (options.Count == 0 && technique is { Kind: "natural_harmonic" })
                throw new TabException("TAB_TECHNIQUE", "harmonic node has no playable string on this guitar",
                    reference, source: technique.Source, noteSource: sources.GetValueOrDefault(reference));
            if (options.Count == 0)
                throw new TabException("TAB_RANGE", "pitch outside guitar range", reference,
                    source: sources.GetValueOrDefault(reference), noteSource: sources.GetValueOrDefault(reference));
            declared.TryGetValue(reference, out var constraint);
            if (constraint is not null)
            {
                if (constraint.Fret is not null && constraint.String is null)
                    throw new TabException("TAB_CONSTRAINT", "fret requires a string", reference);
                options = options.Where(p => (constraint.String is null || p.String == constraint.String) &&
                    (constraint.Fret is null || p.Fret == constraint.Fret) &&
                    (constraint.MinFret is null || p.Fret >= constraint.MinFret) &&
                    (constraint.MaxFret is null || p.Fret <= constraint.MaxFret)).ToArray();
                if (options.Count == 0) throw new TabException("TAB_CONSTRAINT", "position does not match pitch or guitar", reference,
                    source: constraint.Source ?? sources.GetValueOrDefault(reference), related: constraint.RelatedSources.Select(s => new TabRelatedEvent(reference, s,
                        sources.GetValueOrDefault(reference))).ToArray(), noteSource: sources.GetValueOrDefault(reference));
            }
            options = options.Where(p => p.Fret >= settings.MinFret && (settings.MaxFret is null || p.Fret <= settings.MaxFret)).ToArray();
            if (options.Count == 0)
                throw new TabException(constraint is null ? "TAB_RANGE" : "TAB_CONSTRAINT",
                    "position violates the hard fret range", reference, source: constraint?.Source ?? sources.GetValueOrDefault(reference),
                    related: constraint?.RelatedSources.Select(s => new TabRelatedEvent(reference, s, sources.GetValueOrDefault(reference))).ToArray(),
                    noteSource: sources.GetValueOrDefault(reference));
            available.Add(options);
            candidateCount += options.Count;
            if (maxCandidates is { } candidateLimit && options.Count > candidateLimit)
            {
                prunedCandidates += options.Count - candidateLimit;
                options = options.Take(candidateLimit).ToArray();
            }
            choices.Add(options);
        }
        foreach (var connection in connections)
        {
            var sourceStep = stepOf[connection.FromRef.EventIndex];
            var targetStep = stepOf[connection.ToRef.EventIndex];
            if (!available[sourceStep].Any(sourcePosition => available[targetStep].Any(targetPosition =>
                    ConnectionOk(connection.Kind, sourcePosition, targetPosition))))
            {
                var related = new List<TabRelatedEvent>
                    { new(connection.FromRef, connection.Source, sources.GetValueOrDefault(connection.FromRef)) };
                foreach (var reference in new[] { connection.FromRef, connection.ToRef })
                    if (declared.TryGetValue(reference, out var constraint))
                    {
                        related.Add(new TabRelatedEvent(reference, constraint.Source, sources.GetValueOrDefault(reference)));
                        related.AddRange(constraint.RelatedSources.Select(s => new TabRelatedEvent(reference, s,
                            sources.GetValueOrDefault(reference))));
                    }
                throw new TabException("TAB_TECHNIQUE",
                    $"{connection.Label} endpoints have no legal position on one string", connection.ToRef,
                    source: connection.Source, related: related, noteSource: sources.GetValueOrDefault(connection.ToRef));
            }
        }
        var states = new List<State> { new([], null, 0, [], []) };
        long expansions = 0;
        long statesGenerated = 0;
        int peakStates = 1;
        Rational previousEnd = 0;
        TabSearchResult Result(string status, TabArrangement? arrangement = null, bool optimal = false, TabEventRef? reference = null,
            IReadOnlyList<TabRelatedEvent>? related = null)
        {
            if (status == "no_solution" && reference is { } current && declared.TryGetValue(current, out var currentConstraint))
                related = (related ?? []).Concat(currentConstraint.RelatedSources.Select(s => new TabRelatedEvent(current, s,
                    sources.GetValueOrDefault(current)))).ToArray();
            TabDiagnostic[] diagnostics = status == "no_solution" ? [new TabDiagnostic("TAB_NO_SOLUTION", "no legal string assignment", reference,
                    reference is { } r ? (declared.TryGetValue(r, out var constraint) ? constraint.Source : null) ?? sources.GetValueOrDefault(r) : null,
                    related, reference is { } noteRef ? sources.GetValueOrDefault(noteRef) : null)] : optimal ? [] :
                [new TabDiagnostic("TAB_BUDGET_EXHAUSTED", "search was limited before optimality or infeasibility was proven")];
            if (arrangement is not null)
                arrangement = new(arrangement.TrackIndex, arrangement.Settings, arrangement.Duration, arrangement.Events,
                    arrangement.Positions, arrangement.Cost, optimal, diagnostics, arrangement.Declarations,
                    arrangement.EffectiveConstraints, arrangement.NoteTechniques, arrangement.Connections);
            return new(status, arrangement, optimal, expansions, candidateCount, prunedCandidates, prunedStates, diagnostics,
                statesGenerated, peakStates);
        }
        TabArrangement MakeArrangement(State state)
        {
            var mapped = new TabPosition[events.Length];
            var positionByIndex = new Dictionary<int, TabPosition>();
            for (var i = 0; i < ordered.Length; i++)
            {
                mapped[ordered[i].Index] = state.Path[i];
                positionByIndex[ordered[i].Index] = state.Path[i];
            }
            var connectionStates = connections.Select(connection => new TabConnectionState(connection.Kind,
                connection.FromRef, connection.ToRef, positionByIndex[connection.FromRef.EventIndex],
                positionByIndex[connection.ToRef.EventIndex], connection.Line, connection.Source)).ToArray();
            return new(trackIndex, settings, track.Music.Duration, events, mapped, state.Cost, declarations:
                Enumerable.Range(0, events.Length).Select(i => musicDeclared.GetValueOrDefault(new TabEventRef(trackIndex, i))),
                effectiveConstraints: Enumerable.Range(0, events.Length).Select(i => declared.GetValueOrDefault(new TabEventRef(trackIndex, i))),
                noteTechniques: noteTechniques, connections: connectionStates);
        }
        for (var step = 0; step < ordered.Length; step++)
        {
            var note = ordered[step].Event;
            var eventIndex = ordered[step].Index;
            var next = new Dictionary<string, State>();
            states.Sort(Order);
            foreach (var state in states)
            {
                var active = state.Active.Where(x => ordered[x.Step].Event.Start + ordered[x.Step].Event.Duration > note.Start).ToArray();
                var occupied = active.Select(x => x.Position.String).ToHashSet();
                var pending = state.Pending.ToDictionary(x => x.Target, x => x.Position);
                incoming.TryGetValue(eventIndex, out var connection);
                TabPosition? sourcePosition = null;
                if (connection is not null)
                {
                    if (!pending.TryGetValue(eventIndex, out var found)) continue;
                    sourcePosition = found;
                }
                foreach (var position in choices[step])
                {
                    if (occupied.Contains(position.String)) continue;
                    if (connection is not null && !ConnectionOk(connection.Kind, sourcePosition!.Value, position)) continue;
                    if (expansions >= maxExpansions)
                    {
                        statesGenerated += next.Count;
                        peakStates = Math.Max(peakStates, next.Count);
                        if (step == ordered.Length - 1 && next.Count > 0)
                            return Result("success", MakeArrangement(next.Values.OrderBy(x => x, Order).First()));
                        return Result("budget_exhausted");
                    }
                    expansions++;
                    var movement = state.Previous is null || note.Start > previousEnd ? 0 :
                        (long)settings.ShiftCost * Math.Abs(position.Fret - state.Previous.Value.Fret) + Math.Abs(position.String - state.Previous.Value.String);
                    var fretted = active.Select(x => x.Position.Fret).Where(fret => fret > 0).ToList();
                    if (position.Fret > 0) fretted.Add(position.Fret);
                    var span = fretted.Count > 1 ? fretted.Max() - fretted.Min() : 0;
                    var preference = settings.PreferredFret is { } preferred ? 2L * Math.Abs((long)position.Fret - preferred) : 0;
                    if (settings.PreferOpen && position.Fret != 0) preference += 2;
                    var newPending = new Dictionary<int, TabPosition>(pending);
                    if (connection is not null) newPending.Remove(eventIndex);
                    if (outgoing.TryGetValue(eventIndex, out var outgoingConnection))
                        newPending[outgoingConnection.ToRef.EventIndex] = position;
                    var pendingKey = newPending.OrderBy(x => x.Key)
                        .Select(x => (Target: x.Key, Position: x.Value)).ToArray();
                    var candidate = new State([..active, (step, position)], position,
                        state.Cost + position.Fret + movement + span + preference, [..state.Path, position], pendingKey);
                    var key = Key(candidate);
                    if (!next.TryGetValue(key, out var old) || Order.Compare(candidate, old) < 0) next[key] = candidate;
                }
            }
            if (next.Count == 0)
            {
                if (prunedCandidates > 0 || prunedStates > 0) return Result("budget_exhausted");
                var related = new List<TabRelatedEvent>();
                for (var earlier = 0; earlier < step; earlier++)
                    if (ordered[earlier].Event.Start + ordered[earlier].Event.Duration > note.Start)
                    {
                        var reference = new TabEventRef(trackIndex, ordered[earlier].Index);
                        related.Add(new(reference, declared.TryGetValue(reference, out var previousConstraint) ? previousConstraint.Source : null,
                            sources.GetValueOrDefault(reference)));
                        if (previousConstraint is not null)
                            related.AddRange(previousConstraint.RelatedSources.Select(s => new TabRelatedEvent(reference, s,
                                sources.GetValueOrDefault(reference))));
                    }
                foreach (var connection in connections)
                    if (ordered[step].Index == connection.FromRef.EventIndex ||
                        ordered[step].Index == connection.ToRef.EventIndex)
                    {
                        related.Add(new(connection.FromRef, connection.Source,
                            sources.GetValueOrDefault(connection.FromRef)));
                        related.Add(new(connection.ToRef, connection.Source,
                            sources.GetValueOrDefault(connection.ToRef)));
                    }
                return Result("no_solution", optimal: true, reference: new(trackIndex, ordered[step].Index), related: related.AsReadOnly());
            }
            statesGenerated += next.Count;
            peakStates = Math.Max(peakStates, next.Count);
            states = [..next.Values];
            if (maxStates is { } stateLimit && states.Count > stateLimit)
            {
                states.Sort(Order);
                prunedStates += states.Count - stateLimit;
                if (stateLimit == 0 && step == ordered.Length - 1)
                    return Result("success", MakeArrangement(states[0]));
                states = states.Take(stateLimit).ToList();
                if (states.Count == 0) return Result("budget_exhausted");
            }
            var end = note.Start + note.Duration;
            if (end > previousEnd) previousEnd = end;
        }
        states.Sort(Order);
        var best = states[0];
        return Result("success", MakeArrangement(best), optimal: prunedCandidates == 0 && prunedStates == 0);
    }
}
