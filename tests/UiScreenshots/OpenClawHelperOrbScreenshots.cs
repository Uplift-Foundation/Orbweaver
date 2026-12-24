using System.IO;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-591: a running OpenClaw helper beside the session that started it, as the
// gateway block builds their statuses: the helper drawn as a team member (the
// smaller circle), wearing its own persona's picture and not its agent's. The
// arrow between them is a separate window a single orb capture cannot hold; that
// the pair is made is pinned in tests/UiTests/OpenClawHelperScanTests. The third
// capture is the same helper before its persona has been found: its label's
// initials and no borrowed face.
[Collection("Settings")]
public class OpenClawHelperOrbScreenshots
{
    private const string Lead = "openclaw:agent:fern:dashboard:p";
    private const string Helper = "openclaw:agent:fern:subagent:h";

    private static byte[] Face(SKColor colour)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(144, 144, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(colour);
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.DrawCircle(72, 58, 30, paint);
            canvas.DrawOval(72, 136, 50, 40, paint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static SessionStatus Status(string title, string lead) => new()
    {
        Source = SessionSource.OpenClaw,
        State = "idle",
        Title = title,
        Color = "purple",
        Lead = lead,
        Agent = lead.Length > 0 ? title : "",
    };

    [AvaloniaFact]
    public void AHelperBesideItsLead()
    {
        try
        {
            OpenClawSessions.SetIdentitiesForTests(new Dictionary<string, OpenClawSessions.AgentIdentity>
            {
                ["fern"] = new("Grace", "🌸", Face(new SKColor(0x8A, 0x4F, 0xC9))),
            });
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var (sessions, _) = OpenClawSessions.Parse(JsonDocument.Parse($$"""
                {"sessions":[{"key":"agent:fern:subagent:h","classification":"subagent","label":"Mags: team check-in",
                  "lastActivityAt":{{now}},"hasActiveRun":true}]}
                """).RootElement, DateTime.UtcNow);
            OpenClawSessions.SetSnapshotForTests(sessions);

            var pending = new OrbWindow(Helper);
            pending.UpdateFrom(Status("Mags: team check-in", Lead));
            ScreenshotHelper.Capture(pending, "openclaw-helper-orb-pending.png");

            OpenClawHelperPersonas.SetForTests("fern", "mags",
                new("Mags Delgado", null, null, Face(new SKColor(0xD9, 0x7A, 0x2B))));

            var lead = new OrbWindow(Lead);
            lead.UpdateFrom(Status("Grace — Planning", ""));
            ScreenshotHelper.Capture(lead, "openclaw-helper-orb-lead.png");

            var member = new OrbWindow(Helper);
            member.UpdateFrom(Status("Mags Delgado", Lead));
            ScreenshotHelper.Capture(member, "openclaw-helper-orb-member.png");

            Stitch("openclaw-helper-orbs.png", "openclaw-helper-orb-lead.png",
                "openclaw-helper-orb-member.png", "openclaw-helper-orb-pending.png");
        }
        finally
        {
            OpenClawSessions.SetSnapshotForTests(Array.Empty<OpenClawSessions.Session>());
            OpenClawSessions.SetIdentitiesForTests(new Dictionary<string, OpenClawSessions.AgentIdentity>());
            OpenClawHelperPersonas.Clear();
        }
    }

    // Left to right at three times size, so the pair reads as one picture in the PR comment.
    private static void Stitch(string output, params string[] inputs)
    {
        var parts = inputs.Select(n => SKBitmap.Decode(Path.Combine(ScreenshotHelper.OutputDir, n))).ToList();
        const int gap = 16;
        const float scale = 3;

        using var surface = SKSurface.Create(new SKImageInfo(
            (int)((parts.Sum(p => p.Width) + gap * (parts.Count - 1)) * scale),
            (int)(parts.Max(p => p.Height) * scale), SKColorType.Bgra8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Scale(scale);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.High };

        var x = 0;
        foreach (var part in parts)
        {
            surface.Canvas.DrawBitmap(part, x, 0, paint);
            x += part.Width + gap;
            part.Dispose();
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(Path.Combine(ScreenshotHelper.OutputDir, output));
        data.SaveTo(file);
    }
}
