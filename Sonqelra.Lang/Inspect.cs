using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Sonqelra.Backends;
using Sonqelra.Core;
using Sonqelra.Tablature;

namespace Sonqelra.Lang;

/// <summary>Machine-readable score inspection shared by the CLI and the editor.</summary>
public static class Inspect
{
    public const string Schema = "sonqelra-inspect/1";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static long[] Fraction(Rational value) =>
        [(long)value.Numerator, (long)value.Denominator];

    private static Dictionary<string, object?>? Location(TabSourceSpan? source) => source is null
        ? null
        : new Dictionary<string, object?>
        {
            ["file"] = source.Filename,
            ["line"] = source.StartLine,
            ["column"] = source.StartColumn
        };

    private static Dictionary<string, object?> Diagnostic(TabDiagnostic diagnostic) => new()
    {
        ["code"] = diagnostic.Code,
        ["message"] = diagnostic.Message,
        ["severity"] = "error",
        ["event"] = diagnostic.Reference?.EventIndex,
        ["location"] = Location(diagnostic.Source),
        ["note_location"] = Location(diagnostic.NoteSource),
        ["related"] = (diagnostic.Related ?? []).Select(item => new Dictionary<string, object?>
        {
            ["event"] = item.Reference.EventIndex,
            ["location"] = Location(item.Source),
            ["note_location"] = Location(item.NoteSource)
        }).ToArray()
    };

    private static Dictionary<string, object?> TechniqueJson(NoteTechnique technique)
    {
        var data = new Dictionary<string, object?> { ["kind"] = technique.Kind };
        if (technique.Kind == "bend")
        {
            data["target"] = technique.Target;
            data["release"] = technique.Release;
        }
        else if (technique.Kind == "natural_harmonic")
        {
            data["node"] = technique.Node;
        }

        return data;
    }

    private static Dictionary<string, object?> ConnectionJson(TabConnection connection) => new()
    {
        ["kind"] = connection.Kind,
        ["from"] = connection.FromRef.EventIndex,
        ["to"] = connection.ToRef.EventIndex,
        ["line"] = connection.Line
    };

    private static Dictionary<string, object?> ConnectionJson(TabConnectionState connection) => new()
    {
        ["kind"] = connection.Kind,
        ["from"] = connection.FromRef.EventIndex,
        ["to"] = connection.ToRef.EventIndex,
        ["from_string"] = connection.FromPosition.String,
        ["from_fret"] = connection.FromPosition.Fret,
        ["to_string"] = connection.ToPosition.String,
        ["to_fret"] = connection.ToPosition.Fret,
        ["line"] = connection.Line
    };

    private static Dictionary<string, object?> Settings(TablatureSettings settings) => new()
    {
        ["display"] = settings.Display,
        ["tuning"] = settings.Guitar.Tuning.ToArray(),
        ["frets"] = settings.Guitar.Frets,
        ["capo"] = settings.Guitar.Capo,
        ["min_fret"] = settings.MinFret,
        ["max_fret"] = settings.MaxFret,
        ["preferred_fret"] = settings.PreferredFret,
        ["prefer_open"] = settings.PreferOpen,
        ["shift_cost"] = settings.ShiftCost
    };

    private static Dictionary<string, object?> TrackReport(Score score, int index,
        Dictionary<int, TabArrangement> arrangements)
    {
        var track = score.Tracks[index];
        var entry = new Dictionary<string, object?>
        {
            ["index"] = index,
            ["name"] = track.Name,
            ["instrument"] = track.Instrument,
            ["percussion"] = track.IsPercussion,
            ["tablature"] = null,
            ["status"] = "not_tablature",
            ["optimal"] = false,
            ["cost"] = 0,
            ["positions"] = Array.Empty<object>(),
            ["techniques"] = Array.Empty<object>(),
            ["connections"] = Array.Empty<object>(),
            ["diagnostics"] = Array.Empty<object>()
        };
        if (track.Tablature is not null)
        {
            entry["tablature"] = Settings(track.Tablature);
            TabSearchResult search;
            try
            {
                search = PolyphonicGuitarArranger.Arrange(score, index);
            }
            catch (TabException error)
            {
                entry["status"] = error.Status;
                entry["diagnostics"] = new[] { Diagnostic(error.Diagnostic) };
                return entry;
            }

            entry["status"] = search.Status;
            entry["optimal"] = search.Optimal;
            entry["diagnostics"] = search.Diagnostics.Select(Diagnostic).ToArray();
            if (search.Arrangement is not null)
            {
                var arrangement = search.Arrangement;
                try
                {
                    GuitarArranger.Validate(score, index, arrangement);
                }
                catch (TabException error)
                {
                    entry["status"] = error.Status;
                    entry["diagnostics"] = search.Diagnostics.Select(Diagnostic)
                        .Append(Diagnostic(error.Diagnostic)).ToArray();
                    return entry;
                }

                arrangements[index] = arrangement;
                entry["cost"] = arrangement.Cost;
                entry["positions"] = arrangement.Events.Select((note, eventIndex) => new Dictionary<string, object?>
                {
                    ["event"] = eventIndex,
                    ["start"] = Fraction(note.Start),
                    ["duration"] = Fraction(note.Duration),
                    ["midi"] = note.Pitch.Midi,
                    ["string"] = arrangement.Positions[eventIndex].String,
                    ["fret"] = arrangement.Positions[eventIndex].Fret,
                    ["techniques"] = arrangement.NoteTechniques[eventIndex].Select(TechniqueJson).ToArray()
                }).ToArray();
                entry["techniques"] = arrangement.NoteTechniques
                    .Select(items => items.Select(TechniqueJson).ToArray()).ToArray();
                entry["connections"] = arrangement.Connections.Select(ConnectionJson).ToArray();
            }
        }
        else
        {
            try
            {
                var (techniques, connections) = GuitarTechniques.Expand(track.Music, index);
                entry["techniques"] = techniques.Select(items => items.Select(TechniqueJson).ToArray()).ToArray();
                entry["connections"] = connections.Select(ConnectionJson).ToArray();
            }
            catch (TabException error)
            {
                entry["diagnostics"] = new[] { Diagnostic(error.Diagnostic) };
            }
        }

        return entry;
    }

    private static object[] SupportRows() => TechniqueCatalog.Support.Select(item => (object)new Dictionary<string, object?>
    {
        ["technique"] = item.Technique,
        ["label"] = item.Label,
        ["model"] = item.Model,
        ["musicxml"] = item.MusicXml,
        ["import"] = item.Import,
        ["midi"] = item.Midi
    }).ToArray();

    public static string InspectSource(string source, string filename = "<string>", string? musicxmlPath = null)
    {
        var result = Compiler.CompileSource(source, filename);
        var report = new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["file"] = filename,
            ["scores"] = Array.Empty<object>(),
            ["diagnostics"] = Array.Empty<object>(),
            ["support"] = SupportRows()
        };
        Score? preview = null;
        Dictionary<int, TabArrangement>? previewArrangements = null;
        var scores = new List<object>();
        foreach (var scoreResult in result.Scores)
        {
            var score = scoreResult.Score;
            var arrangements = new Dictionary<int, TabArrangement>();
            var tracks = new List<object>();
            for (var index = 0; index < score.Tracks.Count; index++)
                tracks.Add(TrackReport(score, index, arrangements));

            scores.Add(new Dictionary<string, object?> { ["title"] = score.Title, ["tracks"] = tracks.ToArray() });
            if (preview is null)
            {
                preview = score;
                previewArrangements = arrangements;
            }
        }

        report["scores"] = scores.ToArray();
        if (musicxmlPath is not null && preview is not null)
        {
            try
            {
                MusicXml.Export(preview, musicxmlPath, previewArrangements);
                report["musicxml"] = new Dictionary<string, object?> { ["path"] = musicxmlPath, ["status"] = "written" };
            }
            catch (TabException error)
            {
                report["musicxml"] = new Dictionary<string, object?> { ["path"] = musicxmlPath, ["status"] = "error" };
                report["diagnostics"] = new[] { Diagnostic(error.Diagnostic) };
            }
        }

        return JsonSerializer.Serialize(report, Options);
    }

    public static string ErrorJson(Exception exception, string filename)
    {
        var span = (exception as SonqelraException)?.Span;
        var report = new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["file"] = filename,
            ["scores"] = Array.Empty<object>(),
            ["support"] = Array.Empty<object>(),
            ["diagnostics"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["code"] = "SONQELRA_ERROR",
                    ["message"] = exception.Message,
                    ["severity"] = "error",
                    ["event"] = null,
                    ["note_location"] = null,
                    ["location"] = span is null ? null : new Dictionary<string, object?>
                    {
                        ["file"] = span.Filename,
                        ["line"] = span.Start.Line,
                        ["column"] = span.Start.Column
                    },
                    ["related"] = Array.Empty<object>()
                }
            }
        };
        return JsonSerializer.Serialize(report, Options);
    }
}
