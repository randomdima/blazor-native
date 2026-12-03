using BlazorNative.Dom;
using BlazorNative.Mirror;

namespace BlazorNative.Tests;

/// <summary>
/// A host page whose one <c>iframe</c> shows a mirrored view (Mirror-Plan.md N5), driven as a host's loop would: the
/// views applied before each update and told after it; the guest pumped by the test, in the same thread.
/// </summary>
internal sealed class MirrorHost
{
    public const string Source = "/apps/guest/";

    public readonly Document Document;
    public readonly DocumentView View;
    public readonly Interaction Interaction;
    public readonly MirrorViews Views;
    public readonly MirrorApplier Applier;
    public readonly MirrorChannel GuestChannel;
    /// <summary>The viewport in device px.</summary>
    public readonly int Width, Height;

    /// <param name="width">The host's viewport in CSS px; the frame fills it, borderless, at its origin, so a nested point is a host point.</param>
    /// <param name="before">Markup before the frame in the host's body.</param>
    public MirrorHost(int width = 800, int height = 600, float ratio = 1, string before = "", string after = "")
    {
        (Width, Height) = App.UiPage.DeviceSize((width, height), ratio);
        string page = $$"""
            <!DOCTYPE html>
            <html><head><style>
            html, body { margin: 0; }
            iframe { display: block; border: 0; width: {{width}}px; height: {{height}}px; }
            </style></head><body>{{before}}<iframe id="view" src="{{Source}}"></iframe>{{after}}</body></html>
            """;
        (Document, View) = MarkupPage.Load(page, view => view.DeviceScale = ratio);
        Interaction = new Interaction(View, View.Style);
        Views = new MirrorViews(Interaction);
        (MirrorChannel host, MirrorChannel guest) = MirrorChannel.CreatePair();
        GuestChannel = guest;
        Applier = new MirrorApplier(host, TextPorts.Vendored);
        Views.Add(Source, Applier);
    }

    public Element Frame => Document.GetElementById("view");

    /// <summary>The nested document's interaction, once shown.</summary>
    public Interaction Nested => View.Frames.InteractionOf(Frame);

    public Document NestedDocument => Applier.Document;

    /// <summary>A host frame: the views applied, the update, the views told.</summary>
    public void FrameUpdate()
    {
        Views.Apply();
        View.Update(Width, Height);
        Views.Shown();
    }

    /// <summary>
    /// Host frames and guest pumps in turn until neither has anything more to do: what crossed is applied and answered.
    /// <paramref name="pumpGuest"/> returns whether the guest received or sent anything.
    /// </summary>
    public void Settle(Func<bool> pumpGuest, int rounds = 50)
    {
        int idle = 0;
        for (int i = 0; i < rounds && idle < 2; i++)
        {
            FrameUpdate();
            bool busy = pumpGuest();
            idle = busy || Applier.WantsFrame ? 0 : idle + 1;
        }
    }
}
