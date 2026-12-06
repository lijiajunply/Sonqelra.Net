using System.ComponentModel;
using System.Diagnostics;
using System.Xml;
using System.Xml.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Globalization;
using Sonqelra.Core;

namespace Sonqelra.Backends;

public sealed record EngravingResult(IReadOnlyList<string> Outputs, string Stdout, string Stderr);

public sealed class EngravingException(string code, string message, string stdout = "", string stderr = "", Exception? inner = null)
    : Exception($"{code}: {message}", inner)
{
    public string Code { get; } = code;
    public string Stdout { get; } = stdout;
    public string Stderr { get; } = stderr;
}

/// <summary>Optional MuseScore adapter. MusicXML export does not require MuseScore.</summary>
public static class Engraving
{
    private static string PrepareMuseScoreInput(string source, string directory)
    {
        XDocument document;
        try { document = XDocument.Load(source); }
        catch (XmlException) { return source; }
        var changed = false;
        foreach (var part in document.Descendants().Where(e => e.Name.LocalName == "part"))
        {
            var alternate = part.Descendants().Where(e => e.Name.LocalName == "staff-details" &&
                e.Elements().Any(c => c.Name.LocalName == "staff-type" && c.Value == "alternate"))
                .Select(e => (string?)e.Attribute("number") ?? "1").ToHashSet();
            foreach (var note in part.Descendants().Where(e => e.Name.LocalName == "note"))
            {
                var staff = note.Elements().FirstOrDefault(e => e.Name.LocalName == "staff")?.Value ?? "1";
                var cue = note.Elements().FirstOrDefault(e => e.Name.LocalName == "cue");
                if (alternate.Contains(staff) && cue is not null) { cue.Remove(); changed = true; }
            }
        }
        foreach (var details in document.Descendants().Where(e => e.Name.LocalName == "staff-details"))
        {
            XElement? Child(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);
            var capoNode = Child(details, "capo");
            if (capoNode is null || int.Parse(capoNode.Value) == 0) continue;
            var capo = int.Parse(capoNode.Value);
            foreach (var tuning in details.Elements().Where(e => e.Name.LocalName == "staff-tuning"))
            {
                try
                {
                    var step = Child(tuning, "tuning-step") ?? throw new ArgumentException("Missing tuning step");
                    var alter = Child(tuning, "tuning-alter");
                    var octave = Child(tuning, "tuning-octave") ?? throw new ArgumentException("Missing tuning octave");
                    var original = new Pitch(step.Value.Single(), alter is null ? 0 : int.Parse(alter.Value), int.Parse(octave.Value));
                    var effective = Pitch.FromMidi(checked(original.Midi + capo));
                    step.Value = effective.Step.ToString(); octave.Value = effective.Octave.ToString();
                    alter?.Remove();
                    if (effective.Accidental != 0) step.AddAfterSelf(new XElement(step.Name.Namespace + "tuning-alter", effective.Accidental));
                    changed = true;
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or OverflowException)
                { throw new EngravingException("RENDER_TUNING", "Cannot adapt capo tuning for MuseScore", inner: ex); }
            }
        }
        if (!changed) return source;
        var adapted = Path.Combine(directory, "input.musicxml");
        document.Save(adapted);
        return adapted;
    }

    public static EngravingResult RenderMusicXml(string inputFile, string outputFile, string executable = "mscore", int timeoutSeconds = 60)
    {
        var source = Path.GetFullPath(inputFile);
        var destination = Path.GetFullPath(outputFile);
        var extension = Path.GetExtension(destination).ToLowerInvariant();
        if (extension is not (".svg" or ".pdf")) throw new ArgumentException("output format must be PDF or SVG");
        if (!File.Exists(source)) throw new ArgumentException("input MusicXML file does not exist");
        if (timeoutSeconds <= 0 || timeoutSeconds > int.MaxValue / 1000) throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
        var directory = Path.Combine(Path.GetTempPath(), "sonqelra-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var temporary = Path.Combine(directory, "score" + extension);
            var renderSource = PrepareMuseScoreInput(source, directory);
            var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            info.ArgumentList.Add("-o"); info.ArgumentList.Add(temporary); info.ArgumentList.Add(renderSource);
            using var process = new Process { StartInfo = info };
            try { process.Start(); }
            catch (Win32Exception ex)
            {
                var code = ex.NativeErrorCode is 2 or 3 ? "RENDER_TOOL_MISSING" : "RENDER_TOOL_ERROR";
                throw new EngravingException(code, $"Unable to start engraver: {ex.Message}", inner: ex);
            }
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutSeconds * 1000))
            {
                process.Kill(entireProcessTree: true); process.WaitForExit();
                throw new EngravingException("RENDER_TIMEOUT", $"Engraver exceeded {timeoutSeconds} seconds", stdout.Result, stderr.Result);
            }
            if (process.ExitCode != 0)
                throw new EngravingException("RENDER_FAILED", $"Engraver exited with status {process.ExitCode}", stdout.Result, stderr.Result);
            var pages = extension == ".svg"
                ? Directory.GetFiles(directory, "score-*.svg")
                    .Select(path => (Path: path, Match: Regex.Match(Path.GetFileName(path), @"^score-([0-9]+)\.svg$", RegexOptions.CultureInvariant)))
                    .Where(item => item.Match.Success)
                    .OrderBy(item => BigInteger.Parse(item.Match.Groups[1].Value, CultureInfo.InvariantCulture))
                    .ThenBy(item => item.Path, StringComparer.Ordinal).Select(item => item.Path).ToList()
                : new List<string>();
            if (File.Exists(temporary)) pages.Insert(0, temporary);
            if (pages.Count == 0) throw new EngravingException("RENDER_OUTPUT_MISSING", "Engraver produced no output", stdout.Result, stderr.Result);
            var outputs = new List<string>();
            foreach (var page in pages)
            {
                var suffix = Path.GetFileNameWithoutExtension(page)["score".Length..];
                var target = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetFileNameWithoutExtension(destination) + suffix + Path.GetExtension(destination));
                File.Copy(page, target, overwrite: true); outputs.Add(target);
            }
            return new EngravingResult(outputs.AsReadOnly(), stdout.Result, stderr.Result);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
