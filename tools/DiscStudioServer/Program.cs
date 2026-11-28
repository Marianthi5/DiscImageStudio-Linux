// Disc Studio server: a Linux web front end over Disc Image Studio's own CD engine and
// calibration solvers (DiscImageStudio.Core / .Cd / .Dvd). Burning: wodim (CD), growisofs (DVD).
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DiscImageStudio.Cd;
using DiscImageStudio.Core;
using DiscImageStudio.Core.Calibration;
using DiscImageStudio.Dvd;
using DiscImageStudio.ImageIO;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("DIS_URL") ?? "http://0.0.0.0:5000");
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 300_000_000);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = 300_000_000);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals;
});
var app = builder.Build();

string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
string root = Path.GetFullPath(Environment.GetEnvironmentVariable("DIS_WORK") ?? Path.Combine(home, "DiscImageStudio", "work"));
string device = Environment.GetEnvironmentVariable("DIS_DEVICE") ?? "/dev/sr0";
Directory.CreateDirectory(Path.Combine(root, "targets"));
Directory.CreateDirectory(Path.Combine(root, "designs"));
var store = new Store(root);
var jobs = new JobRunner();
var tr = Translator.Load(Path.Combine(AppContext.BaseDirectory, "catalogs"));

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/work/{**path}", (string path) =>
{
    string full = Path.GetFullPath(Path.Combine(root, path));
    if (!full.StartsWith(root + Path.DirectorySeparatorChar) || !File.Exists(full)) return Results.NotFound();
    string type = Path.GetExtension(full).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".json" => "application/json",
        ".wav" => "audio/wav", _ => "application/octet-stream",
    };
    return Results.File(full, type, enableRangeProcessing: true);
});

// ---------------------------------------------------------------- state
app.MapGet("/api/state", () => Results.Ok(new
{
    @params = store.Params,
    kind = store.ActiveKind,
    imageRadius = store.Params.ImageRadiusMm,
    job = jobs.Snapshot(),
    targets = store.ListTargets(),
    designs = store.ListDesigns(),
}));

app.MapPost("/api/params", (DiscParams p) =>
{
    p = p with { Kind = store.ActiveKind };
    string? err = p.Validate();
    if (err is not null) return Results.BadRequest(new { error = err });
    store.SaveParams(p with { Source = p.Source ?? "edited by hand" });
    return Results.Ok(store.Params);
});

app.MapPost("/api/params/reset", () => { store.SaveParams(DiscParams.DefaultFor(store.ActiveKind)); return Results.Ok(store.Params); });

app.MapPost("/api/kind", (KindRequest r) => { store.SetKind(r.Kind); return Results.Ok(store.Params); });

app.MapGet("/api/presets", () => Results.Ok(Presets.List(store.ActiveKind, tr)));

app.MapPost("/api/presets/apply", (PresetRequest r) =>
{
    var preset = Presets.List(store.ActiveKind, tr).FirstOrDefault(x => x.Id == r.Id);
    if (preset is null) return Results.BadRequest(new { error = "Unknown preset." });
    var p = store.Params with
    {
        R0 = preset.R0, R1 = preset.R1, Sectors = preset.Sectors, UsableSectors = preset.UsableSectors,
        PitchLinear = preset.PitchLinear, PitchQuadratic = preset.PitchQuadratic, PitchCubic = preset.PitchCubic,
        Source = "preset: " + preset.Name,
    };
    store.SaveParams(p);
    return Results.Ok(store.Params);
});

app.MapPost("/api/job/cancel", () => { jobs.Cancel(); return Results.Ok(); });

// ---------------------------------------------------------------- drive
app.MapGet("/api/drive", async () =>
{
    if (jobs.Snapshot().Running && jobs.Snapshot().UsesDrive) return Results.Ok(new { busy = true });
    var info = await DriveInfo.Read(device);
    if (!info.Present) return Results.Ok(new { busy = false, present = false, type = "none" });
    if (info.Kind == "cd")
    {
        var udev = await Shell.Run("udevadm", $"info -q property -n {device}");
        var atip = await Shell.Run("wodim", $"dev={device} -atip", TimeSpan.FromSeconds(40));
        long? leadOut = Regex.Match(atip.Output, @"ATIP start of lead out:\s*(\d+)") is { Success: true } m ? long.Parse(m.Groups[1].Value) : null;
        string? manufacturer = Regex.Match(atip.Output, @"Manufacturer:\s*(.+)") is { Success: true } mm ? mm.Groups[1].Value.Trim() : null;
        return Results.Ok(new
        {
            busy = false, present = true, discKind = "cd", type = leadOut is null && info.Type == "CD-ROM" ? "CD (pressed or unknown)" : info.Type,
            blank = info.Blank, erasable = atip.Output.Contains("Is erasable"), recordable = leadOut is not null,
            capacitySectors = leadOut, manufacturer,
            label = Regex.Match(udev.Output, @"ID_FS_LABEL=(.*)") is { Success: true } lm ? lm.Groups[1].Value.Trim() : null,
        });
    }
    return Results.Ok(new
    {
        busy = false, present = true, discKind = info.Kind, type = info.Type, blank = info.Blank, erasable = info.Erasable,
        recordable = info.Blank && info.Kind == "dvd" && info.Type is "DVD-R" or "DVD+R" or "DVD-RW" or "DVD+RW",
        capacitySectors = info.TotalSectors, manufacturer = info.MediaId, label = (string?)null,
    });
});

app.MapPost("/api/drive/sectors", async () =>
{
    var info = await DriveInfo.Read(device);
    long? sectors = null;
    if (info.Kind == "cd")
    {
        var atip = await Shell.Run("wodim", $"dev={device} -atip", TimeSpan.FromSeconds(40));
        if (Regex.Match(atip.Output, @"ATIP start of lead out:\s*(\d+)") is { Success: true } m) sectors = long.Parse(m.Groups[1].Value);
    }
    else if (info.Kind == "dvd" && info.Blank) sectors = info.TotalSectors;
    if (sectors is null || !info.Present)
        return Results.BadRequest(new { error = "No blank recordable disc in the drive, so its capacity can't be read." });
    store.SetKind(info.Kind);
    var p = store.Params;
    // Keep a preset's measured usable count when it still fits the disc; otherwise use the conservative rule.
    store.SaveParams(p with { Sectors = sectors.Value, UsableSectors = p.UsableSectors is { } u && u <= sectors.Value ? u : null,
        Source = (p.Source ?? "") + $" · capacity read from disc{(info.MediaId is { Length: > 0 } id ? " (" + id + ")" : "")}" });
    return Results.Ok(store.Params);
});

app.MapPost("/api/drive/eject", async () => { await Shell.Run("eject", device); return Results.Ok(); });

app.MapPost("/api/drive/erase", (EraseRequest r) =>
{
    bool ok = jobs.Start(r.Full ? "Erase CD-RW (full)" : "Erase CD-RW (quick)", true, async ctx =>
    {
        int code = await Shell.Stream("wodim", ["dev=" + device, "blank=" + (r.Full ? "all" : "fast"), "-v"], ctx);
        if (code != 0) throw new Exception("wodim could not erase the disc. Is it a CD-RW?");
        ctx.Log("Erased. The disc is blank now.");
    });
    return ok ? Results.Ok() : Results.Conflict(new { error = "Another job is running." });
});

app.MapPost("/api/burn", (BurnRequest r) =>
{
    string full = Path.GetFullPath(Path.Combine(root, r.Track));
    if (!full.StartsWith(root) || !File.Exists(full)) return Results.BadRequest(new { error = "Track not found." });
    int speed = r.Speed is >= 1 and <= 48 ? r.Speed : 16;
    bool dvd = full.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
    bool ok = jobs.Start(r.Dummy ? "Dummy burn (laser off)" : "Burning", true, async ctx =>
    {
        string tool = dvd ? "growisofs" : "wodim";
        List<string> args = dvd
            ? ["-dvd-compat", "-speed=" + speed, "-Z", device + "=" + full]
            : ["dev=" + device, "speed=" + speed, "-dao", "-audio", "-v", full];
        if (r.Dummy) args.Insert(dvd ? 0 : 3, dvd ? "-use-the-force-luke=dummy" : "-dummy");
        int code = await Shell.Stream(tool, args, ctx);
        if (code != 0) throw new Exception($"{tool} exited with code {code}. See the log above.");
        ctx.Log(r.Dummy ? "Dummy burn finished. A real burn should work." : "Burn finished.");
        if (!r.Dummy) await Shell.Run("eject", device);
    });
    return ok ? Results.Ok() : Results.Conflict(new { error = "Another job is running." });
});

// ---------------------------------------------------------------- calibration targets
app.MapPost("/api/targets", (NewTargetRequest r) =>
{
    var p = store.Params;
    CalibrationArtwork art = r.Stage switch
    {
        "coarse" => CalibrationArtwork.AngleSweepBands,
        "boundary" => CalibrationArtwork.WavyBoundary,
        "fine" => CalibrationArtwork.ReferenceCross,
        _ => throw new BadHttpRequestException("Unknown stage"),
    };
    CalibrationTarget target;
    try
    {
        target = CalibrationTarget.Create(p.ToCalibration(), artwork: art);
    }
    catch (Exception ex) { return Results.BadRequest(new { error = tr.T(ex.Message) }); }
    var options = new CalibrationFitOptions(RadiusRangeMm: art == CalibrationArtwork.WavyBoundary ? .01 : .02,
        AutoRange: art == CalibrationArtwork.WavyBoundary ? false : null);
    string id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{r.Stage}";
    string dir = store.TargetDir(id);
    Directory.CreateDirectory(dir);
    CalibrationSessionJson.Save(Path.Combine(dir, "track.calibration.json"),
        new CalibrationSession(target, [], options, p.Interleave));
    File.WriteAllText(Path.Combine(dir, "meta.json"), JsonSerializer.Serialize(new TargetMeta(id, r.Stage, p, DateTime.Now)));
    Render.TargetPreview(target, Path.Combine(dir, "pattern.png"), 1400);
    bool ok = jobs.Start($"Generating {r.Stage} calibration {(p.IsDvd ? "image" : "track")}", false, async ctx =>
    {
        if (p.IsDvd)
        {
            ctx.Log("Writing the DVD image (about 4.7 GB). This takes a few minutes.");
            string iso = Path.Combine(dir, "track.iso");
            var watch = Task.Run(async () =>
            {
                long total = (long)target.Parameters.OutputSectors * 2048;
                while (!ctx.Token.IsCancellationRequested && !File.Exists(Path.Combine(dir, "track.ready")))
                {
                    try { if (File.Exists(iso)) ctx.Progress(new FileInfo(iso).Length / (double)total); } catch { }
                    await Task.Delay(1000);
                }
            });
            await Task.Run(() => DvdImageGenerator.GenerateCalibration(target, iso, DiscParams.DvdOptionsFor(target), ctx.Token), ctx.Token);
        }
        else
            await Task.Run(() => CdTrackGenerator.GeneratePattern(target, Path.Combine(dir, "track.wav"), p.Interleave,
                pr => ctx.Progress(pr.Fraction), ctx.Token), ctx.Token);
        File.WriteAllText(Path.Combine(dir, "track.ready"), p.TrackFile);
        ctx.Log($"Calibration {(p.IsDvd ? "image" : "track")} ready: targets/{id}/{p.TrackFile}");
    });
    if (!ok) { Directory.Delete(dir, true); return Results.Conflict(new { error = "Another job is running." }); }
    return Results.Ok(new { id });
});

app.MapDelete("/api/targets/{id}", (string id) =>
{
    string dir = store.TargetDir(id);
    if (Directory.Exists(dir)) Directory.Delete(dir, true);
    return Results.Ok();
});

app.MapPost("/api/targets/{id}/photo", async (string id, HttpRequest req) =>
{
    string dir = store.TargetDir(id);
    if (!Directory.Exists(dir)) return Results.NotFound();
    var form = await req.ReadFormAsync();
    var file = form.Files.FirstOrDefault();
    if (file is null) return Results.BadRequest(new { error = "No photo uploaded." });
    foreach (var old in Directory.GetFiles(dir, "overlay-*.png")) File.Delete(old);
    File.Delete(Path.Combine(dir, "solve.json"));
    await using (var fs = File.Create(Path.Combine(dir, "photo.jpg"))) await file.CopyToAsync(fs);
    return Results.Ok(new { url = $"/work/targets/{id}/photo.jpg?v={DateTime.Now.Ticks}" });
});

app.MapPost("/api/targets/{id}/marks", async (string id, HttpRequest req) =>
{
    string dir = store.TargetDir(id);
    if (!Directory.Exists(dir)) return Results.NotFound();
    using var reader = new StreamReader(req.Body);
    File.WriteAllText(Path.Combine(dir, "marks.json"), await reader.ReadToEndAsync());
    return Results.Ok();
});

app.MapPost("/api/targets/{id}/solve", async (string id, SolveRequest r) =>
{
    string dir = store.TargetDir(id);
    string photo = Path.Combine(dir, "photo.jpg");
    if (!File.Exists(photo)) return Results.BadRequest(new { error = "Upload a photo of this disc first." });
    var session = CalibrationSessionJson.Load(Path.Combine(dir, "track.calibration.json"));
    var target = session.Target;
    var meta = JsonSerializer.Deserialize<TargetMeta>(File.ReadAllText(Path.Combine(dir, "meta.json")))!;

    var rect = CalibrationPhotoRectifier.Fit(r.Outer.Select(P.ToPoint).ToArray(), r.Hole.Select(P.ToPoint).ToArray(), 60, 7.5);
    if (!rect.Succeeded || rect.Transform is null)
        return Results.BadRequest(new { error = "Photo rectification failed: " + tr.T(rect.Message) });
    var t = rect.Transform;
    CalibrationPoint Mm(P p) => t.SourceToDisc(new(p.X, p.Y));

    var options = (session.FitOptions ?? new CalibrationFitOptions()) with
    {
        SearchCenter = target.Parameters,
        AdaptiveRobustScale = true,
    };
    var response = new SolveResponse { OuterRmsPx = rect.OuterRmsPixels, HoleRmsPx = rect.HoleRmsPixels, Stage = meta.Stage, Transform = t.DiscToSourceMatrix9 };
    try
    {
        await Task.Run(() =>
        {
            if (target.HasWideAddressBands)
            {
                var edges = r.Edges ?? [];
                var order = CalibrationRingFitter.WideBandEdgeOrder;
                var obs = edges.Select((p, i) => (p, i)).Where(e => e.p is not null && e.i < order.Count)
                    .Select(e => { var mm = Mm(e.p!); return new CalibrationRingObservation(order[e.i], Math.Sqrt(mm.X * mm.X + mm.Y * mm.Y), [mm]); })
                    .ToArray();
                response.PointsMm = obs.Select(o => o.Points![0]).ToList();
                var radial = CalibrationRingFitter.Fit(target, obs);
                response.Warnings.AddRange(radial.Warnings.Select(tr.T));
                var c0 = radial.Candidates.FirstOrDefault();
                bool accepted = radial.Succeeded && c0 is not null
                    && c0.Parameters.InnerRadiusMm >= 7.5 && c0.Parameters.OuterRadiusMm <= 60 && c0.RmsErrorMm <= .35 && c0.MaxErrorMm <= .8;
                bool sixOnRay = obs.Length == 6 && obs.All(a => obs.All(b =>
                    Math.Abs(Math.IEEERemainder(Bearing(a.Points![0]) - Bearing(b.Points![0]), 360)) <= 3));
                response.Succeeded = radial.Succeeded;
                if (accepted && sixOnRay && target.HasAngleSweep)
                {
                    var raster = RasterCodec.LoadBgra32(photo);
                    var sweep = CalibrationAngleSweepReader.Read(target, obs, 63, Render.Sampler(raster, t),
                        Bearing(obs[0].Points![0]));
                    if (sweep.Corrected is { } corr && corr.InnerRadiusMm >= 7.5 && corr.OuterRadiusMm <= 60 && corr.OuterRadiusMm > corr.InnerRadiusMm)
                        response.Candidates.Add(Cand.From("Angle-corrected (recommended)", corr, 0, c0!.RmsErrorMm, c0.MaxErrorMm, 0, true));
                    else response.Warnings.Add($"The angle markers could not be read ({sweep.Status}). Using the wide-band estimate only. Better light or a sharper photo may help.");
                }
                else if (!sixOnRay && obs.Length == 6)
                    response.Warnings.Add("The six points are not on one straight line from the centre, so the angle markers were not read.");
                foreach (var (c, i) in radial.Candidates.Select((c, i) => (c, i)))
                    response.Candidates.Add(Cand.From(i == 0 ? "Wide-band estimate" : $"Wide-band candidate {i + 1}", c.Parameters,
                        c.RotationRadians, c.RmsErrorMm, c.MaxErrorMm, c.OutlierCount, i == 0 && accepted));
            }
            else if (target.HasBoundaryPattern)
            {
                var segs = (r.Segments ?? []).Select((s, i) => new CalibrationBoundarySegment(i, s.Select(Mm).ToArray()))
                    .Where(s => s.Points.Count > 0).ToArray();
                response.Segments = segs.Select(s => s.Points.ToList()).ToList();
                var o = options with { RadiusRangeMm = r.RangeMm ?? .01, FitDvdPitch = false, AutoRange = false };
                var fit = CalibrationBoundaryFitter.Fit(target, segs, o);
                Fill(response, fit, r.RangeMm ?? .01, false);
            }
            else
            {
                var trace = (r.Trace ?? []).Select(Mm).ToArray();
                response.PointsMm = trace.ToList();
                var o = options with { FitDvdPitch = r.FitPitch, RadiusRangeMm = r.RangeMm ?? .02, AutoRange = r.RangeMm is null };
                var (fit, range, expanded) = FitWithAutoRange(target, [new CalibrationCrossTrace(0, trace)], o, r.RangeMm is null);
                Fill(response, fit, range, expanded);
            }
        });
    }
    catch (Exception ex) { return Results.BadRequest(new { error = tr.T(ex.Message) }); }
    foreach (var old in Directory.GetFiles(dir, "overlay-*.png")) File.Delete(old);
    File.WriteAllText(Path.Combine(dir, "solve.json"), JsonSerializer.Serialize(response, Json.Options));
    return Results.Ok(response);
});

app.MapGet("/api/targets/{id}/overlay/{index:int}", (string id, int index) =>
{
    string dir = store.TargetDir(id);
    string cached = Path.Combine(dir, $"overlay-{index}.png");
    if (!File.Exists(cached))
    {
        var solve = JsonSerializer.Deserialize<SolveResponse>(File.ReadAllText(Path.Combine(dir, "solve.json")), Json.Options)!;
        var target = CalibrationSessionJson.Load(Path.Combine(dir, "track.calibration.json")).Target;
        var raster = RasterCodec.LoadBgra32(Path.Combine(dir, "photo.jpg"));
        var cand = index >= 0 && index < solve.Candidates.Count ? solve.Candidates[index] : null;
        Render.Overlay(raster, new CalibrationPhotoTransform(solve.Transform), target, solve, cand, cached, 1600);
    }
    return Results.File(cached, "image/png");
});

app.MapPost("/api/targets/{id}/apply/{index:int}", (string id, int index) =>
{
    string dir = store.TargetDir(id);
    var solve = JsonSerializer.Deserialize<SolveResponse>(File.ReadAllText(Path.Combine(dir, "solve.json")), Json.Options)!;
    if (index < 0 || index >= solve.Candidates.Count) return Results.BadRequest(new { error = "No such candidate." });
    var c = solve.Candidates[index];
    var meta = JsonSerializer.Deserialize<TargetMeta>(File.ReadAllText(Path.Combine(dir, "meta.json")))!;
    var p = store.ParamsFor(meta.Params.Kind);
    // Wide bands estimate radii at constant pitch; their zero pitch terms are not a measurement.
    p = solve.Stage == "coarse"
        ? p with { R0 = c.R0, R1 = c.R1, Sectors = c.Sectors }
        : p with { R0 = c.R0, R1 = c.R1, Sectors = c.Sectors, PitchLinear = c.PitchLinear, PitchQuadratic = c.PitchQuadratic, PitchCubic = c.PitchCubic };
    store.SaveParams(p with { Source = $"{solve.Stage} calibration {id}, {c.Label}" });
    return Results.Ok(store.Params);
});

// ---------------------------------------------------------------- designs (the actual picture)
app.MapPost("/api/designs", async (HttpRequest req) =>
{
    var form = await req.ReadFormAsync();
    var file = form.Files.FirstOrDefault();
    if (file is null) return Results.BadRequest(new { error = "No layout image received." });
    double D(string k, double d) => double.TryParse(form[k], CultureInfo.InvariantCulture, out var v) ? v : d;
    var tone = new ToneProfile(Math.Clamp(D("dither", .75), 0, 1), (int)D("levels", 2) == 4 ? 4 : 2,
        Math.Clamp(D("brightness", 0), -64, 64), form["gamma"] == "true").Normalized();
    var p = store.Params;
    string name = Regex.Replace(form["name"].ToString(), "[^A-Za-z0-9_-]", "");
    string id = $"{DateTime.Now:yyyyMMdd-HHmmss}{(name.Length > 0 ? "-" + name : "")}";
    string dir = store.DesignDir(id);
    Directory.CreateDirectory(dir);
    string layout = Path.Combine(dir, "layout.png");
    await using (var fs = File.Create(layout)) await file.CopyToAsync(fs);
    File.WriteAllText(Path.Combine(dir, "meta.json"), JsonSerializer.Serialize(new { id, @params = p, tone = new { tone.DitherStrength, tone.Levels, tone.Brightness, tone.SrgbLinearization }, created = DateTime.Now }));
    bool ok = jobs.Start(p.IsDvd ? "Generating picture image (DVD)" : "Generating picture track", false, async ctx =>
    {
        await Task.Run(() =>
        {
            if (p.IsDvd)
            {
                var opts = p.ToDvd(tone);
                string iso = Path.Combine(dir, "track.iso");
                ctx.Log("Writing the DVD image (about 4.7 GB). This takes a few minutes.");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Token);
                long total = (long)opts.OutputSectors * 2048;
                var watch = Task.Run(async () =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        try { if (File.Exists(iso)) ctx.Progress(.9 * new FileInfo(iso).Length / total); } catch { }
                        await Task.Delay(1000);
                    }
                });
                DvdImageGenerator.Generate(new DvdImageRequest(layout, iso, opts), null, ctx.Token);
                cts.Cancel();
                ctx.Log("Rendering preview…");
                DvdTonePreview.Render(layout, Path.Combine(dir, "preview.png"), opts, 1400, 4, ctx.Token);
            }
            else
            {
                var cd = p.ToCd();
                CdTrackGenerator.Generate(layout, Path.Combine(dir, "track.wav"), cd, p.Interleave, true,
                    pr => ctx.Progress(pr.Fraction * .85), ctx.Token, tone);
                ctx.Log("Rendering read-back preview…");
                CdTrackGenerator.PreviewTrack(Path.Combine(dir, "track.wav"), Path.Combine(dir, "preview.png"), cd, 1400, 48, p.Interleave, ctx.Token);
            }
            ctx.Progress(1);
        }, ctx.Token);
        File.WriteAllText(Path.Combine(dir, "track.ready"), p.TrackFile);
        ctx.Log($"Picture {(p.IsDvd ? "image" : "track")} ready: designs/{id}/{p.TrackFile}");
    });
    if (!ok) { Directory.Delete(dir, true); return Results.Conflict(new { error = "Another job is running." }); }
    return Results.Ok(new { id });
});

app.MapDelete("/api/designs/{id}", (string id) =>
{
    string dir = store.DesignDir(id);
    if (Directory.Exists(dir)) Directory.Delete(dir, true);
    return Results.Ok();
});

// Synthetic end-to-end check: fake a photographed disc whose true geometry is known, then let
// the normal /solve route recover it. Proves the photo → millimetre → fitter plumbing.
app.MapPost("/api/selftest/{stage}", (string stage, double? dr0, double? dr1) =>
{
    var p = store.Params;
    CalibrationArtwork art = stage switch
    {
        "coarse" => CalibrationArtwork.AngleSweepBands, "boundary" => CalibrationArtwork.WavyBoundary,
        _ => CalibrationArtwork.ReferenceCross,
    };
    var target = CalibrationTarget.Create(p.ToCalibration(), artwork: art);
    var truth = target.Parameters with { InnerRadiusMm = p.R0 + (dr0 ?? .25), OuterRadiusMm = p.R1 + (dr1 ?? -.15) };
    double rot = .3;
    string id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{stage}-selftest";
    string dir = store.TargetDir(id);
    Directory.CreateDirectory(dir);
    var options = new CalibrationFitOptions(RadiusRangeMm: art == CalibrationArtwork.WavyBoundary ? .01 : .02,
        AutoRange: art == CalibrationArtwork.WavyBoundary ? false : null);
    CalibrationSessionJson.Save(Path.Combine(dir, "track.calibration.json"), new CalibrationSession(target, [], options, p.Interleave));
    File.WriteAllText(Path.Combine(dir, "meta.json"), JsonSerializer.Serialize(new TargetMeta(id, stage, p, DateTime.Now)));
    // A tilted camera: rotation, anisotropic scale and some perspective.
    double s = 18, c = Math.Cos(.4), sn = Math.Sin(.4);
    var h = new CalibrationPhotoTransform([s * c, -s * sn * .92, 1500, s * sn, s * c * .86, 1150, 2.2e-4, -1.4e-4, 1]);
    int w = 3000, ht = 2300;
    var inverse = target.CreateInverseMapping(truth, rot);
    byte[] px = new byte[w * ht * 4];
    Parallel.For(0, ht, y =>
    {
        for (int x = 0; x < w; x++)
        {
            var d = h.SourceToDisc(new(x + .5, y + .5));
            double r = Math.Sqrt(d.X * d.X + d.Y * d.Y);
            byte v = r > 60 ? (byte)50 : r < 7.5 ? (byte)20 : r < truth.InnerRadiusMm || r > truth.OuterRadiusMm ? (byte)190
                : inverse(d) is { } src ? (target.Sample(src.X, src.Y) < 128 ? (byte)70 : (byte)215) : (byte)215;
            int o = 4 * (y * w + x); px[o] = px[o + 1] = px[o + 2] = v; px[o + 3] = 255;
        }
    });
    RasterCodec.SavePng(Path.Combine(dir, "photo.jpg"), w, ht, px, grayscale: false);
    var rng = new Random(7);
    P Px(CalibrationPoint mm) { var q = h.DiscToSource(mm); return new(q.X + rng.NextDouble() - .5, q.Y + rng.NextDouble() - .5); }
    List<P> Ring(double r) => Enumerable.Range(0, 10).Select(i => Px(new(r * Math.Cos(i * .63 + .1), r * Math.Sin(i * .63 + .1)))).ToList();
    List<P> Arm(int arm, double a, double b, int n)
    {
        var map = CalibrationCrossPrediction.CreateMapping(target, truth, rot, arm);
        return Enumerable.Range(0, n).Select(i => Px(map(a + (b - a) * i / (n - 1)))).ToList();
    }
    double R(double q) => Math.Sqrt(truth.InnerRadiusMm * truth.InnerRadiusMm + q * (truth.OuterRadiusMm * truth.OuterRadiusMm - truth.InnerRadiusMm * truth.InnerRadiusMm));
    var req = stage switch
    {
        "coarse" => new SolveRequest(Ring(60), Ring(7.5),
            new double[] { .035, .17, .305, .51, .705, .955 }.Select(q => (P?)Px(new(R(q) * Math.Cos(.8), R(q) * Math.Sin(.8)))).ToList(), null, null, false, null),
        "boundary" => new SolveRequest(Ring(60), Ring(7.5), null,
            [Arm(0, truth.InnerRadiusMm + .5, truth.OuterRadiusMm - .5, 40), Arm(1, truth.InnerRadiusMm + .5, truth.OuterRadiusMm - .5, 40)], null, false, null),
        _ => new SolveRequest(Ring(60), Ring(7.5), null, null, Arm(0, truth.InnerRadiusMm + .3, truth.OuterRadiusMm - .3, 33), true, null),
    };
    File.WriteAllText(Path.Combine(dir, "marks.json"), JsonSerializer.Serialize(req, Json.Options));
    return Results.Ok(new { id, truth = new { r0 = truth.InnerRadiusMm, r1 = truth.OuterRadiusMm }, request = req });
});

app.Run();

// ================================================================= helpers
static double Bearing(CalibrationPoint p) => Math.Atan2(p.Y, p.X) * 180 / Math.PI;

static void Fill(SolveResponse response, CalibrationFitResult fit, double range, bool expanded)
{
    response.Succeeded = fit.Succeeded;
    response.RangeMm = range;
    response.RangeExpanded = expanded;
    response.Warnings.AddRange(fit.Warnings.Select(Translator.Current.T));
    foreach (var (c, i) in fit.Candidates.Select((c, i) => (c, i)))
    {
        bool best = fit.Succeeded && c.Parameters == fit.BestParameters && c.RotationRadians == fit.RotationRadians;
        response.Candidates.Add(Cand.From(best ? "Best fit" : $"Candidate {i + 1}", c.Parameters, c.RotationRadians,
            c.RmsErrorMm, c.MaxErrorMm, c.OutlierCount, best && c.RmsErrorMm <= .35 && c.MaxErrorMm <= .8));
    }
}

// Mirrors CalibrationViewModel.FitWithAutoRange: widen the radius box until the optimum is interior.
static (CalibrationFitResult, double, bool) FitWithAutoRange(CalibrationTarget target, IReadOnlyList<CalibrationCrossTrace> traces,
    CalibrationFitOptions options, bool auto)
{
    if (!auto) return (CalibrationCrossFitter.Fit(target, traces, options), options.RadiusRangeMm, false);
    double[] ranges = [options.RadiusRangeMm, 0.1, 0.5, 2, 5];
    CalibrationFitResult? best = null, last = null;
    double bestRange = options.RadiusRangeMm;
    foreach (double range in ranges.Where(r => r >= options.RadiusRangeMm).Distinct().OrderBy(r => r))
    {
        var result = CalibrationCrossFitter.Fit(target, traces, options with { RadiusRangeMm = range });
        last = result;
        if (result.Succeeded && !result.BoundaryLimited) return (result, range, range > options.RadiusRangeMm);
        if (result.Succeeded && (best is null || result.RmsErrorMm < best.RmsErrorMm)) { best = result; bestRange = range; }
        if (!result.Succeeded && result.Warnings.Any(w => w.Contains("至少标出") || w.Contains("覆盖范围太窄")
            || w.Contains("向内回退") || w.Contains("接近半圈") || w.Contains("转角过大"))) break;
    }
    var fallback = best ?? last ?? CalibrationCrossFitter.Fit(target, traces, options);
    return (fallback, bestRange, bestRange > options.RadiusRangeMm);
}

// ================================================================= types
record DiscParams(double R0, double R1, long Sectors, double PitchLinear, double PitchQuadratic, double PitchCubic,
    bool Interleave, string? Source, string Kind = "cd", long? UsableSectors = null)
{
    public static DiscParams Default { get; } = new(24.5, 56.8, 359849, 0, 0, 0, true, "defaults (uncalibrated)");
    public static DiscParams DefaultDvd { get; } = new(24.0, 58.0, 2295104, 0, 0, 0, true, "standard DVD-5 values (uncalibrated)", "dvd");
    public static DiscParams DefaultFor(string kind) => kind == "dvd" ? DefaultDvd : Default;
    [JsonIgnore] public bool IsDvd => Kind == "dvd";
    /// <summary>Half-size of the layout PNG in physical millimetres (the whole picture square).</summary>
    public double ImageRadiusMm => IsDvd ? 58.5 : CdDiscParameters.StandardImageOuterRadiusMm;
    [JsonIgnore] public string TrackFile => IsDvd ? "track.iso" : "track.wav";
    public long ResolvedUsableSectors => IsDvd
        ? DvdDiscPreset.ResolveUsableSectors(checked((uint)Math.Clamp(Sectors, 0, uint.MaxValue)), UsableSectors is { } u ? (uint)u : null)
        : UsableSectors ?? Sectors;
    public string? Validate()
    {
        if (!(R0 >= 15 && R0 < R1 && R1 <= 59)) return "Radii must satisfy 15 ≤ r0 < r1 ≤ 59 mm.";
        if (IsDvd ? Sectors is < 1_500_000 or > 2_500_000 : Sectors is < 100_000 or > 420_000)
            return $"Sector count looks wrong for a {(IsDvd ? "single-layer DVD" : "CD")}.";
        if (!double.IsFinite(PitchLinear) || !double.IsFinite(PitchQuadratic) || !double.IsFinite(PitchCubic)) return "Pitch terms must be numbers.";
        return null;
    }
    public CalibrationParameters ToCalibration() => IsDvd
        ? new(CalibrationDiscKind.Dvd, R0, R1, Sectors, DvdStreamingOptions.StandardChannelBitLengthNm,
            PitchLinear, PitchQuadratic, PitchCubic, UsableSectors: ResolvedUsableSectors)
        : new(CalibrationDiscKind.Cd, R0, R1, Sectors, CdDiscParameters.StandardLinearVelocityMmPerSecond, PitchLinear, PitchQuadratic, PitchCubic);
    // The layout PNG always spans ±ImageRadiusMm of the physical disc, whatever the calibrated radii are.
    public CdDiscParameters ToCd() => new(R0, R1, Sectors, CdDiscParameters.StandardLinearVelocityMmPerSecond, 0,
        CdDiscParameters.StandardImageOuterRadiusMm, PitchLinear, PitchQuadratic, PitchCubic,
        SourceImageOuterRadiusMm: CdDiscParameters.StandardImageOuterRadiusMm);
    public DvdStreamingOptions ToDvd(ToneProfile tone) => new(checked((uint)Sectors), R0, R1,
        DvdStreamingOptions.StandardChannelBitLengthNm, 0, PitchLinear: PitchLinear, PitchQuadratic: PitchQuadratic,
        PitchCubic: PitchCubic, Tone: tone, UsableSectors: checked((uint)ResolvedUsableSectors), SourceImageOuterRadiusMm: ImageRadiusMm);
    /// <summary>Same as CalibrationViewModel.DvdOptions in the Windows app.</summary>
    public static DvdStreamingOptions DvdOptionsFor(CalibrationTarget target) => new(checked((uint)target.Parameters.Sectors),
        target.Parameters.InnerRadiusMm, target.Parameters.OuterRadiusMm, target.Parameters.LinearDensity, 0,
        PitchLinear: target.Parameters.PitchLinear, PitchQuadratic: target.Parameters.PitchQuadratic,
        PitchCubic: target.Parameters.PitchCubic, ReadCompatibility: target.Parameters.DvdReadCompatibility,
        UsableSectors: target.Parameters.UsableSectors is { } usable ? checked((uint)usable) : null,
        ReadCompatibilityMode: target.EffectiveDvdReadCompatibilityMode);
}

record KindRequest(string Kind);
record PresetRequest(string Id);
record PresetInfo(string Id, string Name, double R0, double R1, long Sectors, long? UsableSectors,
    double PitchLinear, double PitchQuadratic, double PitchCubic, bool Measured);

static class Presets
{
    public static List<PresetInfo> List(string kind, Translator tr)
    {
        var list = new List<PresetInfo>();
        string path = Path.Combine(AppContext.BaseDirectory, "built-in-disc-presets.json");
        if (!File.Exists(path)) return list;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty(kind == "dvd" ? "dvdPresets" : "cdPresets", out var arr)) return list;
        foreach (var e in arr.EnumerateArray())
        {
            double D(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
            long? L(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
            string id = e.GetProperty("id").GetString()!;
            string name = e.TryGetProperty("displayName", out var dn) ? tr.T(dn.GetString() ?? id) : id;
            if (e.TryGetProperty("displayNameResourceKey", out var key) && key.GetString() is { } k && tr.T(k) != k) name = tr.T(k);
            long sectors = L("totalSectors") ?? L("sectors") ?? 0;
            if (sectors == 0 || D("innerRadiusMm") == 0) continue;
            if (kind == "dvd" && D("outerRadiusMm") < 50) continue; // 8 cm discs
            list.Add(new(id, name, D("innerRadiusMm"), D("outerRadiusMm"), sectors, L("usableSectors"),
                D("pitchLinear"), D("pitchQuadratic"), D("pitchCubic"),
                D("pitchLinear") != 0 || D("pitchQuadratic") != 0 || D("pitchCubic") != 0));
        }
        return list;
    }
}

/// <summary>Asks the drive directly (SG_IO via dvdinfo.py): profile, blank state, DVD capacity, media ID.</summary>
static class DriveInfo
{
    public record Info(bool Present, string Kind, string Type, bool Blank, bool Erasable, long? TotalSectors, string? MediaId);
    public static async Task<Info> Read(string device)
    {
        string script = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DiscImageStudio", "dvdinfo.py");
        var r = await Shell.Run("python3", $"{script} {device}");
        try
        {
            using var doc = JsonDocument.Parse(r.Output.Trim().Split('\n').Last());
            var e = doc.RootElement;
            bool B(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            string S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            long? L(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
            return new(B("present"), S("kind"), S("type"), B("blank"), B("erasable"), L("totalSectors"), S("mediaId"));
        }
        catch { return new(false, "", "unknown", false, false, null, null); }
    }
}

record TargetMeta(string Id, string Stage, DiscParams Params, DateTime Created);
record NewTargetRequest(string Stage);
record BurnRequest(string Track, bool Dummy, int Speed);
record EraseRequest(bool Full);
record P(double X, double Y) { public static CalibrationPoint ToPoint(P p) => new(p.X, p.Y); }
record SolveRequest(List<P> Outer, List<P> Hole, List<P?>? Edges, List<List<P>>? Segments, List<P>? Trace,
    bool FitPitch, double? RangeMm);

class SolveResponse
{
    public string Stage { get; set; } = "";
    public bool Succeeded { get; set; }
    public double OuterRmsPx { get; set; }
    public double HoleRmsPx { get; set; }
    public double RangeMm { get; set; }
    public bool RangeExpanded { get; set; }
    public double[] Transform { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public List<Cand> Candidates { get; set; } = [];
    public List<CalibrationPoint>? PointsMm { get; set; }
    public List<List<CalibrationPoint>>? Segments { get; set; }
}

class Cand
{
    public string Label { get; set; } = "";
    public double R0 { get; set; }
    public double R1 { get; set; }
    public long Sectors { get; set; }
    public double PitchLinear { get; set; }
    public double PitchQuadratic { get; set; }
    public double PitchCubic { get; set; }
    public double RotationRad { get; set; }
    public double RmsMm { get; set; }
    public double MaxMm { get; set; }
    public int Outliers { get; set; }
    public bool Accepted { get; set; }
    public CalibrationParameters? Full { get; set; }
    public CalibrationParameters Parameters() => Full ?? new(CalibrationDiscKind.Cd, R0, R1, Sectors,
        CdDiscParameters.StandardLinearVelocityMmPerSecond, PitchLinear, PitchQuadratic, PitchCubic);
    public static Cand From(string label, CalibrationParameters p, double rot, double rms, double max, int outliers, bool accepted) => new()
    {
        Label = label, R0 = p.InnerRadiusMm, R1 = p.OuterRadiusMm, Sectors = p.Sectors,
        PitchLinear = p.PitchLinear, PitchQuadratic = p.PitchQuadratic, PitchCubic = p.PitchCubic,
        RotationRad = rot, RmsMm = rms, MaxMm = max, Outliers = outliers, Accepted = accepted, Full = p,
    };
}

static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        WriteIndented = true,
    };
}

class Store(string root)
{
    private readonly object _gate = new();
    private string PathFor(string kind) => Path.Combine(root, kind == "dvd" ? "params-dvd.json" : "params.json");
    private string KindPath => Path.Combine(root, "kind.txt");
    public string ActiveKind
    {
        get { lock (_gate) { try { return File.ReadAllText(KindPath).Trim() == "dvd" ? "dvd" : "cd"; } catch { return "cd"; } } }
    }
    public void SetKind(string kind) { lock (_gate) File.WriteAllText(KindPath, kind == "dvd" ? "dvd" : "cd"); }
    public DiscParams Params => ParamsFor(ActiveKind);
    public DiscParams ParamsFor(string kind)
    {
        kind = kind == "dvd" ? "dvd" : "cd";
        lock (_gate)
        {
            try
            {
                string path = PathFor(kind);
                var p = File.Exists(path) ? JsonSerializer.Deserialize<DiscParams>(File.ReadAllText(path), Json.Options) : null;
                return (p ?? DiscParams.DefaultFor(kind)) with { Kind = kind };
            }
            catch { return DiscParams.DefaultFor(kind); }
        }
    }
    public void SaveParams(DiscParams p)
    {
        lock (_gate)
        {
            File.WriteAllText(PathFor(p.Kind), JsonSerializer.Serialize(p, Json.Options));
            File.AppendAllText(Path.Combine(root, "params-history.jsonl"),
                JsonSerializer.Serialize(new { time = DateTime.Now, p }) + "\n");
        }
    }
    public string TargetDir(string id) => Path.Combine(root, "targets", Safe(id));
    public string DesignDir(string id) => Path.Combine(root, "designs", Safe(id));
    private static string Safe(string id) => Regex.IsMatch(id, "^[A-Za-z0-9_-]+$") ? id : throw new BadHttpRequestException("bad id");

    public object[] ListTargets() => Directory.GetDirectories(Path.Combine(root, "targets")).OrderByDescending(d => d).Select(d =>
    {
        string id = Path.GetFileName(d);
        TargetMeta? meta = null;
        try { meta = JsonSerializer.Deserialize<TargetMeta>(File.ReadAllText(Path.Combine(d, "meta.json"))); } catch { }
        string? marks = File.Exists(Path.Combine(d, "marks.json")) ? File.ReadAllText(Path.Combine(d, "marks.json")) : null;
        string? solve = File.Exists(Path.Combine(d, "solve.json")) ? File.ReadAllText(Path.Combine(d, "solve.json")) : null;
        return (object)new
        {
            id, stage = meta?.Stage, created = meta?.Created, @params = meta?.Params,
            hasTrack = File.Exists(Path.Combine(d, "track.ready")) || (File.Exists(Path.Combine(d, "track.cue")) && File.Exists(Path.Combine(d, "track.wav"))),
            track = File.Exists(Path.Combine(d, "track.iso")) ? $"targets/{id}/track.iso" : $"targets/{id}/track.wav",
            kind = meta?.Params.Kind ?? "cd",
            photo = File.Exists(Path.Combine(d, "photo.jpg")) ? $"/work/targets/{id}/photo.jpg?v={File.GetLastWriteTime(Path.Combine(d, "photo.jpg")).Ticks}" : null,
            marks = marks is null ? (JsonElement?)null : JsonDocument.Parse(marks).RootElement,
            solve = solve is null ? (JsonElement?)null : JsonDocument.Parse(solve).RootElement,
        };
    }).ToArray();

    public object[] ListDesigns() => Directory.GetDirectories(Path.Combine(root, "designs")).OrderByDescending(d => d).Select(d =>
    {
        string id = Path.GetFileName(d);
        return (object)new
        {
            id,
            hasTrack = File.Exists(Path.Combine(d, "track.ready")) || (File.Exists(Path.Combine(d, "preview.png")) && File.Exists(Path.Combine(d, "track.wav"))),
            track = File.Exists(Path.Combine(d, "track.iso")) ? $"designs/{id}/track.iso" : $"designs/{id}/track.wav",
            kind = File.Exists(Path.Combine(d, "track.iso")) ? "dvd" : "cd",
            preview = File.Exists(Path.Combine(d, "preview.png")) ? $"/work/designs/{id}/preview.png" : null,
            layout = $"/work/designs/{id}/layout.png",
        };
    }).ToArray();
}

// ---------------------------------------------------------------- jobs
class JobContext(JobRunner owner, CancellationToken token)
{
    public CancellationToken Token => token;
    public void Log(string line) => owner.Append(line);
    public void Progress(double f) => owner.SetProgress(f);
}

class JobRunner
{
    private readonly object _gate = new();
    private readonly List<string> _log = [];
    private string _name = "";
    private bool _running, _usesDrive;
    private bool? _ok;
    private double _progress;
    private CancellationTokenSource? _cts;

    public record JobSnapshot(string Name, bool Running, bool UsesDrive, bool? Ok, double Progress, string[] Log);
    public JobSnapshot Snapshot() { lock (_gate) return new(_name, _running, _usesDrive, _ok, _progress, _log.TakeLast(300).ToArray()); }
    public void Append(string line) { lock (_gate) { _log.Add(line); if (_log.Count > 2000) _log.RemoveRange(0, 1000); } }
    public void SetProgress(double f) { lock (_gate) _progress = Math.Clamp(f, 0, 1); }
    public void Cancel() { lock (_gate) _cts?.Cancel(); }

    public bool Start(string name, bool usesDrive, Func<JobContext, Task> work)
    {
        lock (_gate)
        {
            if (_running) return false;
            _running = true; _usesDrive = usesDrive; _name = name; _ok = null; _progress = 0; _log.Clear();
            _cts = new CancellationTokenSource();
            _log.Add($"[{DateTime.Now:HH:mm:ss}] {name}…");
        }
        var ctx = new JobContext(this, _cts.Token);
        _ = Task.Run(async () =>
        {
            bool ok = false;
            try { await work(ctx); ok = true; }
            catch (OperationCanceledException) { Append("Cancelled."); }
            catch (Exception ex) { Append("Error: " + Translator.Current.T(ex.Message)); }
            lock (_gate) { _running = false; _ok = ok; if (ok) _progress = 1; _log.Add($"[{DateTime.Now:HH:mm:ss}] {(ok ? "Done" : "Stopped")}."); }
        });
        return true;
    }
}

static class Shell
{
    public record Result(int Code, string Output);
    public static async Task<Result> Run(string file, string args, TimeSpan? timeout = null)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(20));
            try { await p.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { p.Kill(true); }
            return new(p.HasExited ? p.ExitCode : -1, await o + await e);
        }
        catch (Exception ex) { return new(-1, ex.Message); }
    }

    /// <summary>Run a burner command, streaming its \r/\n-separated output into the job log.</summary>
    public static async Task<int> Stream(string file, IEnumerable<string> args, JobContext ctx)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        ctx.Log("$ " + file + " " + string.Join(' ', psi.ArgumentList));
        using var p = Process.Start(psi)!;
        using var reg = ctx.Token.Register(() => { try { p.Kill(true); } catch { } });
        var progressRx = new Regex(@"(\d+) of\s+(\d+) MB written");
        var pctRx = new Regex(@"\(\s*(\d+(?:\.\d+)?)%\)\s*@");
        string? lastProgress = null;
        async Task Pump(StreamReader reader)
        {
            var sb = new StringBuilder();
            var buf = new char[512];
            int n;
            while ((n = await reader.ReadAsync(buf)) > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    char ch = buf[i];
                    if (ch is '\r' or '\n')
                    {
                        string line = sb.ToString().Trim();
                        sb.Clear();
                        if (line.Length == 0) continue;
                        if (pctRx.Match(line) is { Success: true } pm)
                        {
                            ctx.Progress(double.Parse(pm.Groups[1].Value, CultureInfo.InvariantCulture) / 100);
                            lastProgress = line;
                            continue;
                        }
                        if (progressRx.Match(line) is { Success: true } m)
                        {
                            double done = double.Parse(m.Groups[1].Value), total = double.Parse(m.Groups[2].Value);
                            if (total > 0) ctx.Progress(done / total);
                            lastProgress = line;
                            continue;
                        }
                        ctx.Log(line);
                    }
                    else sb.Append(ch);
                }
            }
        }
        await Task.WhenAll(Pump(p.StandardOutput), Pump(p.StandardError));
        await p.WaitForExitAsync();
        if (lastProgress is not null) ctx.Log(lastProgress);
        ctx.Token.ThrowIfCancellationRequested();
        return p.ExitCode;
    }
}

// ---------------------------------------------------------------- rendering
static class Render
{
    public static void TargetPreview(CalibrationTarget target, string path, int size)
    {
        const double canvas = 60;
        byte[] px = new byte[size * size];
        double step = 2 * canvas / size;
        double r0 = target.DrawingInnerRadiusMm, r1 = target.DrawingOuterRadiusMm;
        Parallel.For(0, size, y =>
        {
            double ym = (y + .5) * step - canvas;
            for (int x = 0; x < size; x++)
            {
                double xm = (x + .5) * step - canvas, r = Math.Sqrt(xm * xm + ym * ym);
                px[y * size + x] = r > 60 ? (byte)255 : r < 7.5 ? (byte)255 : r < r0 || r > r1 ? (byte)225 : target.Sample(xm, ym) < 128 ? (byte)0 : (byte)255;
            }
        });
        RasterCodec.SavePng(path, size, size, px, grayscale: true);
    }

    public static Func<double, double, Vector3> Sampler(BgraRaster raster, CalibrationPhotoTransform t)
    {
        int w = raster.Width, h = raster.Height;
        byte[] px = raster.Pixels;
        return (xMm, yMm) =>
        {
            CalibrationPoint s;
            try { s = t.DiscToSource(new(xMm, yMm)); } catch { return Vector3.Zero; }
            double x = s.X - .5, y = s.Y - .5;
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            if (x0 < 0 || y0 < 0 || x0 >= w - 1 || y0 >= h - 1) return Vector3.Zero;
            float fx = (float)(x - x0), fy = (float)(y - y0);
            Vector3 Rgb(int xi, int yi) { int o = 4 * (yi * w + xi); return new(px[o + 2], px[o + 1], px[o]); }
            return Vector3.Lerp(Vector3.Lerp(Rgb(x0, y0), Rgb(x0 + 1, y0), fx),
                Vector3.Lerp(Rgb(x0, y0 + 1), Rgb(x0 + 1, y0 + 1), fx), fy) * (1f / 255);
        };
    }

    /// <summary>Front view of the photo (rectified to millimetres) with the user's marks in cyan
    /// and the candidate's predicted curves in orange, so the fit can be judged by eye.</summary>
    public static void Overlay(BgraRaster raster, CalibrationPhotoTransform t, CalibrationTarget target, SolveResponse solve,
        Cand? cand, string path, int size)
    {
        const double canvas = 63;
        var sample = Sampler(raster, t);
        byte[] px = new byte[size * size * 4];
        double step = 2 * canvas / size;
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                var c = sample((x + .5) * step - canvas, (y + .5) * step - canvas);
                int o = 4 * (y * size + x);
                px[o] = (byte)(c.Z * 255); px[o + 1] = (byte)(c.Y * 255); px[o + 2] = (byte)(c.X * 255); px[o + 3] = 255;
            }
        });
        var canvasDraw = new Canvas(px, size, canvas);
        var cyan = (r: (byte)40, g: (byte)220, b: (byte)255);
        var orange = (r: (byte)255, g: (byte)120, b: (byte)20);
        var magenta = (r: (byte)255, g: (byte)40, b: (byte)200);
        canvasDraw.Circle(60, cyan, 1); canvasDraw.Circle(7.5, cyan, 1);
        if (cand is not null)
        {
            var p = cand.Parameters();
            if (target.HasWideAddressBands)
            {
                canvasDraw.Circle(p.InnerRadiusMm, orange, 2); canvasDraw.Circle(p.OuterRadiusMm, orange, 2);
            }
            else
            {
                int arms = target.HasBoundaryPattern ? 2 : Math.Max(1, target.TraceArmCount);
                for (int arm = 0; arm < arms; arm++)
                {
                    try
                    {
                        var outline = CalibrationCrossPrediction.GetOutline(target, p, p.InnerRadiusMm + .02, p.OuterRadiusMm - .02, cand.RotationRad, arm);
                        canvasDraw.Polyline(outline, orange, arm == 0 ? 3 : 2);
                    }
                    catch { }
                }
            }
        }
        if (solve.Segments is { } segs) foreach (var s in segs) { canvasDraw.Polyline(s, magenta, 1); foreach (var q in s) canvasDraw.Dot(q, cyan, 4); }
        if (solve.PointsMm is { } pts) { if (!target.HasWideAddressBands) canvasDraw.Polyline(pts, magenta, 1); foreach (var q in pts) canvasDraw.Dot(q, cyan, 4); }
        RasterCodec.SavePng(path, size, size, px, grayscale: false);
    }

    sealed class Canvas(byte[] px, int size, double canvasMm)
    {
        private (double, double) Px(CalibrationPoint p) => ((p.X + canvasMm) / (2 * canvasMm) * size, (p.Y + canvasMm) / (2 * canvasMm) * size);
        public void Plot(int x, int y, (byte r, byte g, byte b) c)
        {
            if ((uint)x >= (uint)size || (uint)y >= (uint)size) return;
            int o = 4 * (y * size + x); px[o] = c.b; px[o + 1] = c.g; px[o + 2] = c.r; px[o + 3] = 255;
        }
        public void Disk(double cx, double cy, double rad, (byte, byte, byte) c)
        {
            int r = (int)Math.Ceiling(rad);
            for (int dy = -r; dy <= r; dy++) for (int dx = -r; dx <= r; dx++)
                    if (dx * dx + dy * dy <= rad * rad) Plot((int)Math.Round(cx + dx), (int)Math.Round(cy + dy), c);
        }
        public void Line(CalibrationPoint a, CalibrationPoint b, (byte, byte, byte) c, double width)
        {
            var (x0, y0) = Px(a); var (x1, y1) = Px(b);
            int n = (int)Math.Ceiling(Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0))) + 1;
            for (int i = 0; i <= n; i++) { double f = (double)i / n; Disk(x0 + (x1 - x0) * f, y0 + (y1 - y0) * f, width / 2, c); }
        }
        public void Polyline(IReadOnlyList<CalibrationPoint> pts, (byte, byte, byte) c, double width)
        { for (int i = 1; i < pts.Count; i++) Line(pts[i - 1], pts[i], c, width); }
        public void Circle(double r, (byte, byte, byte) c, double width)
        {
            int n = 720;
            var pts = Enumerable.Range(0, n + 1).Select(i => new CalibrationPoint(r * Math.Cos(i * Math.Tau / n), r * Math.Sin(i * Math.Tau / n))).ToArray();
            Polyline(pts, c, width);
        }
        public void Dot(CalibrationPoint p, (byte, byte, byte) c, double rad) { var (x, y) = Px(p); Disk(x, y, rad, c); }
    }
}

// ---------------------------------------------------------------- English messages from the app's own catalogs
class Translator
{
    public static Translator Current { get; private set; } = new([]);
    private readonly Dictionary<string, string> _en;
    private Translator(Dictionary<string, string> en) => _en = en;
    public static Translator Load(string dir)
    {
        var en = new Dictionary<string, string>();
        if (Directory.Exists(dir))
            foreach (var f in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f));
                    foreach (var prop in doc.RootElement.EnumerateObject())
                        if (prop.Value.ValueKind == JsonValueKind.Object && prop.Value.TryGetProperty("en", out var e))
                            en[prop.Name] = e.GetString() ?? prop.Name;
                }
                catch { }
            }
        return Current = new Translator(en);
    }
    public string T(string s) => _en.TryGetValue(s, out var e) ? e : s;
}
