# RaidDesk text reader. Reads the words in one image with Windows' built-in OCR (Windows.Media.Ocr)
# and prints them as one line of JSON. Windows PowerShell 5.1 can call that Windows API directly,
# so nothing extra is installed. The image is only read; nothing is changed or sent anywhere.
# With -Scales "2,1.5,3" it reads the picture at each zoom and prints a JSON array, one page per zoom:
# small labels that one zoom misreads are often read right at another.
# With -Crops "x,y,w,h;x,y,w,h" it reads only those strips (original pixels), each at every zoom in -Scales:
# a row of identical short labels ("F-1 F-1 F-1") that comes out as junk on the full picture reads cleanly alone.
# With -Bars "x,y,w,h;..." it reads no text: for each area it finds a progress bar (the Tasks tab's Progress
# column) and prints how full it is, 0 to 1, or -1 when there's no bar, as a JSON array.
# With -Ticks "x,y,w,h;..." it reads no text either: it counts the pixels in each area that have the blue of the
# tick the game puts after a finished objective, as a JSON array.
param(
    [Parameter(Mandatory = $true)][string]$Path,
    [double]$Scale = 2.0,
    [string]$Scales = '',
    [string]$Crops = '',
    [string]$Bars = '',
    [string]$Ticks = ''
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]
$null = [Windows.Storage.Streams.IRandomAccessStream, Windows.Storage.Streams, ContentType = WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics, ContentType = WindowsRuntime]
$null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
$null = [Windows.Globalization.Language, Windows.Globalization, ContentType = WindowsRuntime]

$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() |
    Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } |
    Select-Object -First 1

function Wait-WinRt($operation, [Type]$resultType) {
    $task = $asTask.MakeGenericMethod($resultType).Invoke($null, @($operation))
    $null = $task.Wait(-1)
    $task.Result
}

$file = Wait-WinRt ([Windows.Storage.StorageFile]::GetFileFromPathAsync($Path)) ([Windows.Storage.StorageFile])
$stream = Wait-WinRt ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
try {
    $decoder = Wait-WinRt ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
    $width = [double]$decoder.PixelWidth
    $height = [double]$decoder.PixelHeight

    $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage((New-Object Windows.Globalization.Language 'en-US'))
    if ($null -eq $engine) { $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages() }
    if ($null -eq $engine) { throw 'Windows text recognition has no language pack installed.' }

    function Read-Page([double]$want, [double[]]$crop) {
        # Item names in the stash are small; enlarging the picture first makes them much easier to read.
        $max = [double][Windows.Media.Ocr.OcrEngine]::MaxImageDimension
        $cx = 0.0
        $cy = 0.0
        if ($crop) {
            $s = [Math]::Min($want, [Math]::Min($max / $crop[2], $max / $crop[3]))
        }
        else {
            $s = [Math]::Min($want, [Math]::Min($max / $width, $max / $height))
        }
        $transform = New-Object Windows.Graphics.Imaging.BitmapTransform
        $transform.ScaledWidth = [uint32][Math]::Floor($width * $s)
        $transform.ScaledHeight = [uint32][Math]::Floor($height * $s)
        $transform.InterpolationMode = [Windows.Graphics.Imaging.BitmapInterpolationMode]::Cubic
        if ($crop) {
            # Bounds are in the enlarged picture's pixels; words are moved back to the original's.
            $cx = [Math]::Max(0.0, $crop[0])
            $cy = [Math]::Max(0.0, $crop[1])
            $bounds = New-Object Windows.Graphics.Imaging.BitmapBounds
            $bounds.X = [uint32][Math]::Floor($cx * $s)
            $bounds.Y = [uint32][Math]::Floor($cy * $s)
            $bounds.Width = [uint32][Math]::Min([Math]::Floor($crop[2] * $s), $transform.ScaledWidth - $bounds.X)
            $bounds.Height = [uint32][Math]::Min([Math]::Floor($crop[3] * $s), $transform.ScaledHeight - $bounds.Y)
            $transform.Bounds = $bounds
            $cx = $bounds.X / $s
            $cy = $bounds.Y / $s
        }

        $bitmap = Wait-WinRt ($decoder.GetSoftwareBitmapAsync(
                [Windows.Graphics.Imaging.BitmapPixelFormat]::Bgra8,
                [Windows.Graphics.Imaging.BitmapAlphaMode]::Premultiplied,
                $transform,
                [Windows.Graphics.Imaging.ExifOrientationMode]::IgnoreExifOrientation,
                [Windows.Graphics.Imaging.ColorManagementMode]::DoNotColorManage)) ([Windows.Graphics.Imaging.SoftwareBitmap])
        $result = Wait-WinRt ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])

        $lines = New-Object System.Collections.Generic.List[object]
        foreach ($line in $result.Lines) {
            $words = New-Object System.Collections.Generic.List[object]
            foreach ($word in $line.Words) {
                $r = $word.BoundingRect
                $words.Add([pscustomobject]@{
                        text = $word.Text
                        x    = [Math]::Round($r.X / $s + $cx, 1)
                        y    = [Math]::Round($r.Y / $s + $cy, 1)
                        w    = [Math]::Round($r.Width / $s, 1)
                        h    = [Math]::Round($r.Height / $s, 1)
                    })
            }
            $lines.Add([pscustomobject]@{ words = $words.ToArray() })
        }
        [pscustomobject]@{ width = [int]$width; height = [int]$height; lines = $lines.ToArray() }
    }

    $inv = [Globalization.CultureInfo]::InvariantCulture

    function Read-Area([string]$spec) {
        # One area's pixels (BGRA), or $null when it's off the picture.
        $r = [double[]]@($spec.Split(',') | ForEach-Object { [double]::Parse($_.Trim(), $inv) })
        if ($r.Count -ne 4 -or $r[2] -lt 4 -or $r[3] -lt 4) { return $null }
        $x = [uint32][Math]::Max(0, [Math]::Floor($r[0]))
        $y = [uint32][Math]::Max(0, [Math]::Floor($r[1]))
        if ($x -ge $width -or $y -ge $height) { return $null }
        $transform = New-Object Windows.Graphics.Imaging.BitmapTransform
        $bounds = New-Object Windows.Graphics.Imaging.BitmapBounds
        $bounds.X = $x
        $bounds.Y = $y
        $bounds.Width = [uint32][Math]::Min([Math]::Floor($r[2]), $width - $x)
        $bounds.Height = [uint32][Math]::Min([Math]::Floor($r[3]), $height - $y)
        $transform.Bounds = $bounds
        $provider = Wait-WinRt ($decoder.GetPixelDataAsync(
                [Windows.Graphics.Imaging.BitmapPixelFormat]::Bgra8,
                [Windows.Graphics.Imaging.BitmapAlphaMode]::Ignore,
                $transform,
                [Windows.Graphics.Imaging.ExifOrientationMode]::IgnoreExifOrientation,
                [Windows.Graphics.Imaging.ColorManagementMode]::DoNotColorManage)) ([Windows.Graphics.Imaging.PixelDataProvider])
        [pscustomobject]@{ Pixels = $provider.DetachPixelData(); W = [int]$bounds.Width; H = [int]$bounds.Height; X = [int]$x }
    }

    if ($Ticks) {
        # The tick is light blue (about 36,147,181) around a white core; text and bars are grey, the panel dark.
        $counts = New-Object System.Collections.Generic.List[int]
        foreach ($c in $Ticks.Split(';')) {
            if (-not $c.Trim()) { continue }
            $a = Read-Area $c
            if ($null -eq $a) { $counts.Add(0); continue }
            $p = $a.Pixels
            $n = 0
            for ($i = 0; $i -lt $p.Length; $i += 4) {
                $b = [int]$p[$i]; $g = [int]$p[$i + 1]; $r = [int]$p[$i + 2]
                if ($b -ge 120 -and $b - $r -ge 60 -and $g - $r -ge 50) { $n++ }
            }
            $counts.Add($n)
        }
        [Console]::Out.Write((ConvertTo-Json -InputObject @($counts.ToArray()) -Compress))
        return
    }

    if ($Bars) {
        # A bar's empty inside is near black (brightness about 6) and its filled part grey (about 88). The selected
        # row is drawn light, and there the empty inside is a dull grey that can't be told from the background,
        # so its fill is measured against the bar's known width and the left end the other rows show.
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
public static class RaidDeskBars {
    static int Luma(byte[] p, int i) { return (p[i] * 114 + p[i + 1] * 587 + p[i + 2] * 299) / 1000; }
    static bool IsFill(int l) { return l >= 82 && l <= 96; }
    static bool IsDark(int l) { return l <= 11; }
    static int Median(List<int> v) { v.Sort(); return v[v.Count / 2]; }

    // barW: the bar's inside width in pixels. minRows: how many pixel rows tall a bar is at least.
    public static double[] Fill(List<byte[]> areas, int[] widths, int[] heights, int[] xs, double barW, int minRows) {
        int n = areas.Count;
        var result = new double[n];
        var lefts = new List<int>();
        var fillRuns = new List<List<int[]>>();
        for (int a = 0; a < n; a++) {
            byte[] p = areas[a];
            int w = widths[a], h = heights[a];
            var fracs = new List<double>();
            var runs = new List<int[]>();
            int left = -1;
            for (int y = 0; y < h; y++) {
                // Per pixel row: the longest run of dark-or-grey (a plain row's bar inside) and of grey alone.
                int runStart = 0, bestStart = 0, bestLen = 0, fStart = 0, fBestStart = 0, fBestLen = 0;
                for (int x = 0; x <= w; x++) {
                    int l = x < w ? Luma(p, (y * w + x) * 4) : -1;
                    if (!(x < w && (IsDark(l) || IsFill(l)))) {
                        if (x - runStart > bestLen) { bestLen = x - runStart; bestStart = runStart; }
                        runStart = x + 1;
                    }
                    if (!(x < w && IsFill(l))) {
                        if (x - fStart > fBestLen) { fBestLen = x - fStart; fBestStart = fStart; }
                        fStart = x + 1;
                    }
                }
                if (fBestLen >= 2) runs.Add(new[] { xs[a] + fBestStart, fBestLen });
                if (Math.Abs(bestLen - barW) > barW * 0.04 + 2) continue;
                int fill = 0;
                for (int x = bestStart; x < bestStart + bestLen; x++) if (IsFill(Luma(p, (y * w + x) * 4))) fill++;
                // All grey but short of the full width is the selected row's part-filled bar, handled below.
                if (fill == bestLen && fill < barW - 3) continue;
                fracs.Add((double)fill / bestLen);
                left = xs[a] + bestStart;
            }
            if (fracs.Count >= minRows) {
                fracs.Sort();
                result[a] = fracs[fracs.Count / 2];
                lefts.Add(left);
            }
            else result[a] = double.NaN;
            fillRuns.Add(runs);
        }

        int knownLeft = lefts.Count > 0 ? Median(lefts) : -1;
        for (int a = 0; a < n; a++) {
            if (!double.IsNaN(result[a])) continue;
            result[a] = -1;
            // The selected row: a grey run that starts where the bars start and is equally long on enough rows.
            var cands = new List<int[]>();
            foreach (var r in fillRuns[a]) if (r[1] <= barW + 3 && (knownLeft < 0 || Math.Abs(r[0] - knownLeft) <= 2)) cands.Add(r);
            if (cands.Count < minRows) continue;
            var starts = new List<int>();
            foreach (var r in cands) starts.Add(r[0]);
            int start = Median(starts);
            var lens = new List<int>();
            foreach (var r in cands) if (Math.Abs(r[0] - start) <= 1) lens.Add(r[1]);
            if (lens.Count < minRows) continue;
            int len = Median(new List<int>(lens));
            int same = 0;
            foreach (var l in lens) if (Math.Abs(l - len) <= 2) same++;
            if (same >= minRows) result[a] = Math.Min(1.0, len / barW);
        }
        return result;
    }
}
'@
        $areas = New-Object 'System.Collections.Generic.List[byte[]]'
        $ws = New-Object System.Collections.Generic.List[int]
        $hs = New-Object System.Collections.Generic.List[int]
        $xs = New-Object System.Collections.Generic.List[int]
        foreach ($c in $Bars.Split(';')) {
            if (-not $c.Trim()) { continue }
            $r = [double[]]@($c.Split(',') | ForEach-Object { [double]::Parse($_.Trim(), $inv) })
            $x = [uint32][Math]::Max(0, [Math]::Floor($r[0]))
            $y = [uint32][Math]::Max(0, [Math]::Floor($r[1]))
            if ($r.Count -ne 4 -or $x -ge $width -or $y -ge $height -or $r[2] -lt 4 -or $r[3] -lt 4) {
                $areas.Add([byte[]]@()); $ws.Add(0); $hs.Add(0); $xs.Add(0)
                continue
            }
            $transform = New-Object Windows.Graphics.Imaging.BitmapTransform
            $bounds = New-Object Windows.Graphics.Imaging.BitmapBounds
            $bounds.X = $x
            $bounds.Y = $y
            $bounds.Width = [uint32][Math]::Min([Math]::Floor($r[2]), $width - $x)
            $bounds.Height = [uint32][Math]::Min([Math]::Floor($r[3]), $height - $y)
            $transform.Bounds = $bounds
            $provider = Wait-WinRt ($decoder.GetPixelDataAsync(
                    [Windows.Graphics.Imaging.BitmapPixelFormat]::Bgra8,
                    [Windows.Graphics.Imaging.BitmapAlphaMode]::Ignore,
                    $transform,
                    [Windows.Graphics.Imaging.ExifOrientationMode]::IgnoreExifOrientation,
                    [Windows.Graphics.Imaging.ColorManagementMode]::DoNotColorManage)) ([Windows.Graphics.Imaging.PixelDataProvider])
            $areas.Add($provider.DetachPixelData()); $ws.Add([int]$bounds.Width); $hs.Add([int]$bounds.Height); $xs.Add([int]$x)
        }
        # The bar is 225 by 14 pixels on a 1440-pixel-tall screen; the game's menus scale with the height.
        $barW = $height * 225.0 / 1440.0
        $minRows = [int][Math]::Max(3, [Math]::Round($height * 0.006))
        $fills = [RaidDeskBars]::Fill($areas, $ws.ToArray(), $hs.ToArray(), $xs.ToArray(), $barW, $minRows)
        $out = @($fills | ForEach-Object { [Math]::Round($_, 3) })
        [Console]::Out.Write((ConvertTo-Json -InputObject $out -Compress))
        return
    }

    $zooms = @($Scale)
    if ($Scales) { $zooms = @($Scales.Split(',') | ForEach-Object { [double]::Parse($_.Trim(), $inv) }) }

    if ($Crops) {
        $pages = New-Object System.Collections.Generic.List[object]
        foreach ($c in $Crops.Split(';')) {
            if (-not $c.Trim()) { continue }
            $rect = [double[]]@($c.Split(',') | ForEach-Object { [double]::Parse($_.Trim(), $inv) })
            if ($rect.Count -ne 4 -or $rect[2] -lt 4 -or $rect[3] -lt 4 -or $rect[0] -ge $width -or $rect[1] -ge $height) { continue }
            foreach ($z in $zooms) { $pages.Add((Read-Page $z $rect)) }
        }
        [Console]::Out.Write((ConvertTo-Json -InputObject $pages.ToArray() -Depth 6 -Compress))
    }
    elseif ($Scales) {
        $pages = @($zooms | ForEach-Object { Read-Page $_ $null })
        [Console]::Out.Write((ConvertTo-Json -InputObject $pages -Depth 6 -Compress))
    }
    else {
        [Console]::Out.Write(((Read-Page $Scale $null) | ConvertTo-Json -Depth 6 -Compress))
    }
}
finally {
    $stream.Dispose()
}
