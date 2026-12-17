using System.Threading.Tasks;

namespace BlazorNative
{
    /// <summary>
    /// The clipboard copy and paste go through (Interaction-Plan.md §4.7, Cross-Platform-Plan.md X4): the system's where the
    /// platform reaches one (<c>UiPlatform.Clipboard</c>), else <see cref="ProcessClipboard"/>. Used on the UI thread only.
    /// </summary>
    /// <remarks>
    /// Text only (<see cref="TextMime"/>). HTML and images would come as further pairs of a write and a read by MIME type
    /// beside these, a platform not offering one falling back to the text.
    /// </remarks>
    public abstract class UiClipboard
    {
        /// <summary>The format text is offered and asked for in.</summary>
        public const string TextMime = "text/plain;charset=utf-8";

        /// <summary>Puts <paramref name="text"/> on the clipboard, replacing what was there; the platform serves it from then on.</summary>
        public abstract void WriteText(string text);

        /// <summary>The clipboard's text; "" when it holds none.</summary>
        /// <remarks>
        /// Completes on the UI thread: a system clipboard that reads through a pipe (Wayland) completes it inside a later
        /// wait of the platform, so the caller must not block on it.
        /// </remarks>
        public abstract ValueTask<string> ReadTextAsync();
    }

    /// <summary>A clipboard in the process: one string, shared by every document. The fallback with no platform clipboard (headless, tests).</summary>
    public sealed class ProcessClipboard : UiClipboard
    {
        public string Text { get; private set; } = "";

        public override void WriteText(string text) => Text = text ?? "";

        public override ValueTask<string> ReadTextAsync() => ValueTask.FromResult(Text);
    }
}
