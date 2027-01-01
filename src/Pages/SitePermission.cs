using Microsoft.Web.WebView2.Core;
using Kind = Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind;

namespace MyBrowser.Next;

/// <summary>
/// May a site use the location, microphone, camera, etc.: our question instead of the engine's one (notifications are asked about by <see cref="NotifyPermission"/>).
/// "Allow" and "Block" are saved by the engine in its profile and it does not ask again. "Only this time" works until the tab goes to another site,
/// a question closed without an answer is a refusal until the page is loaded again: a page that keeps asking must not pile up questions.
/// </summary>
internal sealed class SitePermission
{
    /// <summary>What we ask about. The rest (autoplay, motion sensors, unknown) the engine decides by itself, without a question.</summary>
    // l10n-keys: site_permission.*
    private static readonly Dictionary<Kind, (string Glyph, string Key)> Known = new()
    {
        [Kind.Geolocation] = ("\uE81D", "site_permission.location"),
        [Kind.Camera] = ("\uE714", "site_permission.camera"),
        [Kind.Microphone] = ("\uE720", "site_permission.microphone"),
        [Kind.ClipboardRead] = ("\uE77F", "site_permission.clipboard"),
        [Kind.MultipleAutomaticDownloads] = ("\uE896", "site_permission.downloads"),
        [Kind.FileReadWrite] = ("\uE8A5", "site_permission.files"),
        [Kind.LocalFonts] = ("\uE8D2", "site_permission.fonts"),
        [Kind.MidiSystemExclusiveMessages] = ("\uEC4F", "site_permission.midi"),
        [Kind.WindowManagement] = ("\uE7F4", "site_permission.windows"),
    };

    /// <summary>Camera and microphone for one call are two requests in a row: they are gathered into one question.</summary>
    private const int GatherMs = 60;

    private enum Answer { Allow, Once, Block, None }

    private sealed class Question(string uri)
    {
        public string Uri => uri;
        public readonly List<Kind> Kinds = [];
        public bool Shown;
        public Task<Answer> Reply = null!;
    }

    private readonly Func<DialogHost?> _host;
    private readonly List<Question> _open = [];
    /// <summary>Answers not saved by the engine: true — allowed this time, false — closed without an answer.</summary>
    private readonly Dictionary<(string Uri, Kind Kind), bool> _forNow = [];
    private CancellationTokenSource _page = new();

    public static void Attach(CoreWebView2 cw, Func<DialogHost?> host) => _ = new SitePermission(cw, host);

    private SitePermission(CoreWebView2 cw, Func<DialogHost?> host)
    {
        _host = host;
        cw.PermissionRequested += OnRequested;
        cw.NavigationStarting += (_, e) =>
        {
            var left = UrlUtil.HostOf(cw.Source) != UrlUtil.HostOf(e.Uri);
            foreach (var (key, allowed) in _forNow.ToList()) if (left || !allowed) _forNow.Remove(key);
            var old = _page;
            _page = new CancellationTokenSource();
            old.Cancel();
        };
    }

    private async void OnRequested(CoreWebView2 sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        var kind = e.PermissionKind;
        if (!Known.ContainsKey(kind)) return;
        var deferral = e.GetDeferral();
        try
        {
            e.State = CoreWebView2PermissionState.Deny;
            e.SavesInProfile = false;
            var uri = e.Uri;
            if (!_forNow.TryGetValue((uri, kind), out var allowed))
            {
                var question = _open.FirstOrDefault(q => q.Uri == uri && (!q.Shown || q.Kinds.Contains(kind)));
                if (question == null)
                {
                    _open.Add(question = new Question(uri));
                    question.Reply = AskAsync(question);
                }
                if (!question.Kinds.Contains(kind)) question.Kinds.Add(kind);
                var answer = await question.Reply;
                allowed = answer is Answer.Allow or Answer.Once;
                e.SavesInProfile = answer is Answer.Allow or Answer.Block;
            }
            if (allowed) e.State = CoreWebView2PermissionState.Allow;
        }
        catch (Exception ex) { Journal.Log(ex); /* the page was closed while we asked */ }
        finally
        {
            try { deferral.Complete(); } catch (Exception ex) { Journal.Log(ex); }
        }
    }

    private async Task<Answer> AskAsync(Question question)
    {
        var page = _page.Token;
        try
        {
            await Task.Delay(GatherMs);
            question.Shown = true;
            if (page.IsCancellationRequested || _host() is not { } dialogs) return Answer.None;
            var wants = Known.Where(k => question.Kinds.Contains(k.Key)).Select(k => (k.Value.Glyph, L.T(k.Value.Key))).ToList();
            var answer = await dialogs.ForPage().SitePermission(UrlUtil.SiteName(question.Uri), wants, page) switch
            {
                0 => Answer.Allow, 1 => Answer.Once, 2 => Answer.Block, _ => Answer.None,
            };
            if (answer is Answer.Once or Answer.None && !page.IsCancellationRequested)
                foreach (var kind in question.Kinds) _forNow[(question.Uri, kind)] = answer == Answer.Once;
            return answer;
        }
        finally { _open.Remove(question); }
    }
}
