using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace RaidDesk.Stash;

public sealed record OcrWord(string Text, double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
}

public sealed record OcrLine(OcrWord[] Words);

/// <summary>Words found in one picture, in the picture's own pixel coordinates.</summary>
public sealed record OcrPage(int Width, int Height, OcrLine[] Lines);

/// <summary>A rectangle of a picture, in its pixels.</summary>
public sealed record OcrRect(double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
}

/// <summary>
/// Runs Tools\ocr.ps1 in Windows PowerShell, which uses Windows' built-in text recognition.
/// It only reads the screenshot file. Nothing touches the game.
/// </summary>
public static class OcrRunner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Zoom levels each screenshot is read at; each catches labels the others misread.</summary>
    public static readonly double[] Zooms = [2.0, 1.5, 3.0];

    public static async Task<OcrPage> ReadAsync(string imagePath, CancellationToken ct)
    {
        var output = await RunAsync(imagePath, [], ct);
        return JsonSerializer.Deserialize<OcrPage>(output, Json) ?? throw new InvalidOperationException("Text recognition returned nothing.");
    }

    /// <summary>Reads the picture once per zoom level (one PowerShell run). The first page is the default zoom.</summary>
    public static async Task<OcrPage[]> ReadPassesAsync(string imagePath, CancellationToken ct)
    {
        var scales = string.Join(",", Zooms.Select(z => z.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var output = await RunAsync(imagePath, ["-Scales", scales], ct);
        var pages = JsonSerializer.Deserialize<OcrPage[]>(output, Json);
        return pages is { Length: > 0 } ? pages : throw new InvalidOperationException("Text recognition returned nothing.");
    }

    /// <summary>Zoom levels for a second look at strips the full picture read as junk.</summary>
    public static readonly double[] StripZooms = [3.0, 4.0];

    /// <summary>Reads only these strips of the picture (original pixels), each at every <see cref="StripZooms"/> level.</summary>
    public static async Task<OcrPage[]> ReadStripsAsync(string imagePath, IReadOnlyList<OcrRect> strips, CancellationToken ct)
    {
        if (strips.Count == 0) return [];
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var crops = string.Join(";", strips.Select(r => string.Join(",", new[] { r.X, r.Y, r.W, r.H }.Select(v => Math.Round(v).ToString(inv)))));
        var scales = string.Join(",", StripZooms.Select(z => z.ToString(inv)));
        var output = await RunAsync(imagePath, ["-Scales", scales, "-Crops", crops], ct);
        return JsonSerializer.Deserialize<OcrPage[]>(output, Json) ?? [];
    }

    /// <summary>
    /// How full the progress bar in each area is, 0 to 1, or -1 where no bar could be measured. Reads no text.
    /// </summary>
    public static async Task<double[]> ReadBarsAsync(string imagePath, IReadOnlyList<OcrRect> areas, CancellationToken ct)
    {
        if (areas.Count == 0) return [];
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var bars = string.Join(";", areas.Select(r => string.Join(",", new[] { r.X, r.Y, r.W, r.H }.Select(v => Math.Round(v).ToString(inv)))));
        var output = await RunAsync(imagePath, ["-Bars", bars], ct);
        var fills = JsonSerializer.Deserialize<double[]>(output, Json) ?? [];
        return fills.Length == areas.Count ? fills : [.. areas.Select(_ => -1.0)];
    }

    /// <summary>How many pixels in each area have the blue of a finished objective's tick. Reads no text.</summary>
    public static async Task<int[]> ReadTicksAsync(string imagePath, IReadOnlyList<OcrRect> areas, CancellationToken ct)
    {
        if (areas.Count == 0) return [];
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var spec = string.Join(";", areas.Select(r => string.Join(",", new[] { r.X, r.Y, r.W, r.H }.Select(v => Math.Round(v).ToString(inv)))));
        var output = await RunAsync(imagePath, ["-Ticks", spec], ct);
        var counts = JsonSerializer.Deserialize<int[]>(output, Json) ?? [];
        return counts.Length == areas.Count ? counts : new int[areas.Count];
    }

    private static async Task<string> RunAsync(string imagePath, string[] extra, CancellationToken ct)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Tools", "ocr.ps1");
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-Path", imagePath }.Concat(extra))
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start Windows PowerShell.");
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await proc.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException("Reading the screenshot took over 2 minutes.");
        }

        var output = await stdout;
        if (proc.ExitCode != 0)
        {
            var error = (await stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            throw new InvalidOperationException("Text recognition failed: " + (error ?? $"exit code {proc.ExitCode}"));
        }
        return output;
    }
}
