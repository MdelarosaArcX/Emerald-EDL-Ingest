using System.Windows.Controls;
using Emerald.Core;
using System.Windows.Input;

namespace Emerald.LiveEdit;

/// <summary>
/// Holding the left button on the timeline and moving scrubs the big screen, like the seek bar of a
/// video player. The click that starts it is the ordinary click - it seeks and selects as before -
/// and from there the playhead follows the pointer until the button is let go.
///
/// Only the strips whose click seeks take part: the ruler, the segments, the ingest lane and the two
/// audio lanes. The graphics and XML lanes keep their own drag, which moves the item.
/// </summary>
public partial class LiveEditWindow
{
    /// <summary>At most this often a seek while scrubbing; the frame let go on is always shown.</summary>
    private const int ScrubEveryMs = 40;

    private Canvas? _scrubOn;
    private bool _scrubMoved;
    private long _scrubFrame = -1;
    private long _scrubSeekMs;

    private void HookScrub()
    {
        foreach (Canvas canvas in new[] { RulerCanvas, TrackCanvas, IngestCanvas, AudioCanvas })
        {
            canvas.MouseMove += Scrub_Move;
            canvas.MouseLeftButtonUp += Scrub_Up;
            canvas.LostMouseCapture += Scrub_LostCapture;
        }

        // The ingest lane also drags its items; see LiveEditWindow.IngestDrag.cs.
        IngestCanvas.MouseMove += Ingest_Move;
    }

    /// <summary>
    /// After a click on <paramref name="canvas"/> has seeked: hold on to the pointer, so moving with
    /// the button down goes on seeking.
    /// </summary>
    private void StartScrub(Canvas canvas, long frame)
    {
        if (_panning || _markDrag is not null || Mouse.LeftButton != MouseButtonState.Pressed) return;

        _scrubOn = canvas;
        _scrubMoved = false;
        _scrubFrame = frame;
        _scrubSeekMs = Environment.TickCount64;

        canvas.CaptureMouse();
    }

    private void Scrub_Move(object sender, MouseEventArgs e)
    {
        if (_scrubOn is not { } canvas || !ReferenceEquals(sender, canvas)) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndScrub();
            return;
        }

        long frame = TimelineZoom.FrameAt(e.GetPosition(canvas).X, ViewStart, ViewSpan,
                                          canvas.ActualWidth, _dayFrames - 1);

        if (frame == _scrubFrame) return;

        // Held still while scrubbing, so the view does not slide out from under the pointer with
        // air. Scrubbing past the edge still brings the view along, through the seek.
        if (!_scrubMoved) Freeze(true, "scrubbing");
        _scrubMoved = true;

        long now = Environment.TickCount64;
        if (now - _scrubSeekMs < ScrubEveryMs) return;

        ScrubTo(frame, now);
        e.Handled = true;
    }

    private void Scrub_Up(object sender, MouseButtonEventArgs e)
    {
        if (_scrubOn is not { } canvas || !ReferenceEquals(sender, canvas)) return;

        // The frame under the pointer when it was let go, even if the last move was skipped.
        if (_scrubMoved)
        {
            long frame = TimelineZoom.FrameAt(e.GetPosition(canvas).X, ViewStart, ViewSpan,
                                              canvas.ActualWidth, _dayFrames - 1);
            if (frame != _scrubFrame) ScrubTo(frame, Environment.TickCount64);
        }

        EndScrub();
    }

    /// <summary>The capture taken away - the window lost focus mid-scrub - ends it where it is.</summary>
    private void Scrub_LostCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(sender, _scrubOn)) EndScrub();
    }

    private void ScrubTo(long frame, long now)
    {
        _scrubFrame = frame;
        _scrubSeekMs = now;

        Seek(frame);
        ShowPosition();
    }

    private void EndScrub()
    {
        if (_scrubOn is not { } canvas) return;

        _scrubOn = null;
        if (canvas.IsMouseCaptured) canvas.ReleaseMouseCapture();

        if (_scrubMoved) Focus();
        _scrubMoved = false;
    }
}
