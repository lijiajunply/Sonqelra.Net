using Sonqelra.Core;

namespace Sonqelra.Tablature;

/// <summary>A fragment whose events share an explicit guitar string or position.</summary>
public sealed class ConstrainedMusic : Music
{
    public Music Source { get; }
    public TabConstraints Constraint { get; }

    public ConstrainedMusic(Music source, int? @string = null, int? fret = null, TabSourceSpan? sourceSpan = null,
        int? minFret = null, int? maxFret = null, IEnumerable<TabSourceSpan>? relatedSources = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (@string is < 1 or > 6) throw new ArgumentOutOfRangeException(nameof(@string));
        if (fret is < 0) throw new ArgumentOutOfRangeException(nameof(fret));
        if (minFret is < 0 || maxFret is < 0 || minFret is not null && maxFret is not null && minFret > maxFret)
            throw new ArgumentException("Invalid hard fret range");
        if (fret is not null && (minFret is not null && fret < minFret || maxFret is not null && fret > maxFret))
            throw new ArgumentException("fret must be inside the hard fret range");
        if (fret is not null && @string is null) throw new ArgumentException("fret requires a string");
        if (@string is null && fret is null && minFret is null && maxFret is null) throw new ArgumentException("at least one guitar constraint is required");
        Source = source;
        Constraint = new TabConstraints(@string, fret, minFret, maxFret)
            { Source = sourceSpan, RelatedSources = Array.AsReadOnly((relatedSources ?? []).ToArray()) };
    }

    public override Rational Duration => Source.Duration;
    public override IEnumerable<Event> IterEvents() => Source.IterEvents();
}

/// <summary>A music fragment with a source location, without changing its events.</summary>
public sealed class SourcedMusic(Music source, TabSourceSpan location) : Music
{
    public Music Source { get; } = source;
    public TabSourceSpan Location { get; } = location;
    public override Rational Duration => Source.Duration;
    public override IEnumerable<Event> IterEvents() => Source.IterEvents();
}

/// <summary>Discards constraints inside a fragment while preserving its music and sources.</summary>
public sealed class UnconstrainedMusic : Music
{
    public Music Source { get; }
    public UnconstrainedMusic(Music source) => Source = source ?? throw new ArgumentNullException(nameof(source));
    public override Rational Duration => Source.Duration;
    public override IEnumerable<Event> IterEvents() => Source.IterEvents();
}

/// <summary>Expand constraints in the same occurrence order as Music.IterEvents.</summary>
public static class GuitarAnnotations
{
    internal static void Validate(TabConstraints constraint, TabEventRef reference)
    {
        if (constraint.String is < 1 or > 6 || constraint.Fret is < 0 || constraint.MinFret is < 0 || constraint.MaxFret is < 0 ||
            constraint.Fret is not null && constraint.String is null ||
            constraint.MinFret is not null && constraint.MaxFret is not null && constraint.MinFret > constraint.MaxFret ||
            constraint.Fret is not null && (constraint.MinFret is not null && constraint.Fret < constraint.MinFret ||
                                            constraint.MaxFret is not null && constraint.Fret > constraint.MaxFret))
            throw new TabException("TAB_CONSTRAINT", "invalid guitar constraint", reference, source: constraint.Source);
    }

    internal static TabConstraints? Merge(TabConstraints? left, TabConstraints? right, TabEventRef? reference = null)
    {
        if (left is null) return right;
        if (right is null) return left;
        TabException Conflict() => new("TAB_CONSTRAINT", "conflicting constraints on the same event", reference,
            source: right.Source, related: reference is { } r ? new[] { left.Source }.Concat(left.RelatedSources)
                .Concat(right.RelatedSources).Where(s => s is not null).Select(s => new TabRelatedEvent(r, s)).ToArray() : null);
        if ((left.String is not null && right.String is not null && left.String != right.String) ||
            (left.Fret is not null && right.Fret is not null && left.Fret != right.Fret))
            throw Conflict();
        var minFret = left.MinFret is null ? right.MinFret : right.MinFret is null ? left.MinFret : Math.Max(left.MinFret.Value, right.MinFret.Value);
        var maxFret = left.MaxFret is null ? right.MaxFret : right.MaxFret is null ? left.MaxFret : Math.Min(left.MaxFret.Value, right.MaxFret.Value);
        var fret = left.Fret ?? right.Fret;
        if (minFret is not null && maxFret is not null && minFret > maxFret ||
            fret is not null && (minFret is not null && fret < minFret || maxFret is not null && fret > maxFret))
            throw Conflict();
        var primary = right.Source ?? left.Source;
        var related = new[] { left.Source }.Concat(left.RelatedSources).Concat([right.Source]).Concat(right.RelatedSources)
            .Where(source => source is not null && source != primary).Cast<TabSourceSpan>().Distinct().ToArray();
        return new(left.String ?? right.String, fret, minFret, maxFret)
            { Source = primary, RelatedSources = Array.AsReadOnly(related) };
    }

    private static IEnumerable<IReadOnlyList<TabConstraints>> Expand(Music music, IReadOnlyList<TabConstraints> inherited)
    {
        switch (music)
        {
            case ConstrainedMusic constrained:
                foreach (var item in Expand(constrained.Source, [..inherited, constrained.Constraint])) yield return item;
                break;
            case UnconstrainedMusic unconstrained:
                foreach (var _ in unconstrained.Source.IterEvents()) yield return inherited;
                break;
            case SourcedMusic sourced:
                foreach (var item in Expand(sourced.Source, inherited)) yield return item;
                break;
            case TechniqueMusic decorated:
                foreach (var item in Expand(decorated.Source, inherited)) yield return item;
                break;
            case IndexedTechniquesMusic indexed:
                foreach (var item in Expand(indexed.Source, inherited)) yield return item;
                break;
            case ConnectionMusic connection:
                foreach (var item in Expand(connection.Left, inherited)) yield return item;
                foreach (var item in Expand(connection.Right, inherited)) yield return item;
                break;
            case Sequence sequence:
                foreach (var child in sequence.Children)
                foreach (var item in Expand(child, inherited)) yield return item;
                break;
            case Sonqelra.Core.Parallel parallel:
                foreach (var child in parallel.Children)
                foreach (var item in Expand(child, inherited)) yield return item;
                break;
            case Repeat repeat:
                for (var i = 0; i < repeat.Count; i++)
                foreach (var item in Expand(repeat.Source, inherited)) yield return item;
                break;
            case Transpose transpose:
                foreach (var item in Expand(transpose.Source, inherited)) yield return item;
                break;
            default:
                // Arbitrary subclasses retain their own event iteration contract.
                foreach (var _ in music.IterEvents()) yield return inherited;
                break;
        }
    }

    public static IReadOnlyDictionary<TabEventRef, TabConstraints> Expand(Music music, int trackIndex = 0)
    {
        var result = new Dictionary<TabEventRef, TabConstraints>();
        var index = 0;
        foreach (var constraints in Expand(music, []))
        {
            var reference = new TabEventRef(trackIndex, index);
            TabConstraints? merged = null;
            foreach (var constraint in constraints)
            {
                Validate(constraint, reference);
                try { merged = Merge(merged, constraint, reference); }
                catch (TabException error)
                {
                    var related = (merged is null ? [] : new[] { merged.Source }.Concat(merged.RelatedSources)
                        .Where(s => s is not null).Select(s => new TabRelatedEvent(reference, s)).ToArray())
                        .Concat(constraint.RelatedSources.Select(s => new TabRelatedEvent(reference, s))).ToArray();
                    throw new TabException("TAB_CONSTRAINT", "conflicting constraints on the same event", reference,
                        error, constraint.Source, related);
                }
            }
            if (merged is not null) result.Add(reference, merged);
            index++;
        }
        return result;
    }

    private static IEnumerable<TabSourceSpan?> ExpandSources(Music music, TabSourceSpan? inherited)
    {
        switch (music)
        {
            case UnconstrainedMusic unconstrained:
                foreach (var item in ExpandSources(unconstrained.Source, inherited)) yield return item;
                break;
            case SourcedMusic sourced:
                foreach (var item in ExpandSources(sourced.Source, sourced.Location)) yield return item;
                break;
            case ConstrainedMusic constrained:
                foreach (var item in ExpandSources(constrained.Source, inherited)) yield return item;
                break;
            case TechniqueMusic decorated:
                foreach (var item in ExpandSources(decorated.Source, inherited)) yield return item;
                break;
            case IndexedTechniquesMusic indexed:
                foreach (var item in ExpandSources(indexed.Source, inherited)) yield return item;
                break;
            case ConnectionMusic connection:
                foreach (var item in ExpandSources(connection.Left, inherited)) yield return item;
                foreach (var item in ExpandSources(connection.Right, inherited)) yield return item;
                break;
            case Sequence sequence:
                foreach (var child in sequence.Children)
                foreach (var item in ExpandSources(child, inherited)) yield return item;
                break;
            case Sonqelra.Core.Parallel parallel:
                foreach (var child in parallel.Children)
                foreach (var item in ExpandSources(child, inherited)) yield return item;
                break;
            case Repeat repeat:
                for (var i = 0; i < repeat.Count; i++)
                foreach (var item in ExpandSources(repeat.Source, inherited)) yield return item;
                break;
            case Transpose transpose:
                foreach (var item in ExpandSources(transpose.Source, inherited)) yield return item;
                break;
            default:
                foreach (var _ in music.IterEvents()) yield return inherited;
                break;
        }
    }

    public static IReadOnlyDictionary<TabEventRef, TabSourceSpan> Sources(Music music, int trackIndex = 0)
    {
        var result = new Dictionary<TabEventRef, TabSourceSpan>();
        var index = 0;
        foreach (var source in ExpandSources(music, null))
        {
            if (source is not null) result.Add(new(trackIndex, index), source);
            index++;
        }
        return result;
    }
}
