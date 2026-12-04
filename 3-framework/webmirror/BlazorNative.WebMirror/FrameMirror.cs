using BlazorNative.Dom;
using BlazorNative.Mirror;

namespace BlazorNative.WebMirror;

/// <summary>
/// One view of the page (Mirror-Plan.md N6) mirrored to the viewers' frames that show it (Web-Mirror-Plan.md WM5): a
/// fan-out of its own over the nested document the host's applier keeps, as the window's document has one. A frame
/// viewer's event is dispatched on the nested element, where the applier's listener sends it on to the guest; its
/// navigation has the guest follow, as a frame's <c>src</c> does; the guest's focus and scroll calls, made through the
/// frame's interaction, reach the frames too.
/// </summary>
/// <remarks>
/// The ids a frame viewer sees are this fan-out's, not the guest's, so its batches, acknowledgements and stale events are
/// its own and the guest's stream to the host is untouched. Made when a frame first asks for the view, which marks the
/// nested document's events from then on (<see cref="MirrorApplier.MarkEvents"/>); dropped when its last frame leaves or
/// the view closes. On the UI thread only.
/// </remarks>
internal sealed class FrameMirror : IDisposable
{
    private readonly Action<UiCall, Element, bool> _called;
    private Interaction _interaction;

    public FrameMirror(MirrorApplier applier)
    {
        Applier = applier;
        applier.MarkEvents();
        FanOut = new MirrorFanOut(applier.Document);
        FanOut.NavigationRequested += applier.Follow;
        _called = (call, element, flag) => WebMirrorService.Forward(FanOut, call, element, flag);
    }

    public MirrorApplier Applier { get; }

    public MirrorFanOut FanOut { get; }

    /// <summary>The frames' connections.</summary>
    public List<ViewerConnection> Connections { get; } = new List<ViewerConnection>();

    /// <summary>The view's document as text last written (<see cref="WebMirrorService.DomVariable"/>).</summary>
    public string Written { get; set; }

    /// <summary>The view is still open with the document this mirrors.</summary>
    public bool Open => Applier.State == MirrorState.Open && Applier.Document == FanOut.Document;

    /// <summary>After the host's update: what changed in the view sent to its frames.</summary>
    public void Flush()
    {
        // The frame's interaction is made when the host first shows the view, and again if the frame is resolved anew.
        if (Applier.Interaction != _interaction)
        {
            if (_interaction != null)
                _interaction.Called -= _called;
            _interaction = Applier.Interaction;
            if (_interaction != null)
                _interaction.Called += _called;
        }
        FanOut.View = Applier.View;                                 // the nested document's view, made when the host first shows it
        FanOut.SetLocation(Applier.Url ?? Applier.Location, Applier.Location);
        FanOut.Flush();
    }

    public void Dispose()
    {
        if (_interaction != null)
            _interaction.Called -= _called;
        FanOut.Dispose();
    }
}
