using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser.Next;

/// <summary>
/// chrome.bookmarks for extensions, on top of MyBrowser bookmarks (the profile's BookmarkStore). The tree is as in Chrome:
/// root "0", bookmarks bar "1", "Other bookmarks" "2" (MyBrowser has none: always empty, everything is written to the bar).
/// Ids of bookmarks and folders are their own ids in MyBrowser.
/// </summary>
public sealed class ExtensionBookmarks
{
    private const string Root = "0", BarId = "1", OtherId = "2";

    private readonly BookmarkStore _store;
    /// <summary>chrome.bookmarks.on* event to all extensions with the bookmarks permission: (kind, arguments).</summary>
    private readonly Action<string, JsonArray> _fire;

    private readonly Action<string> _linkCreated;

    public ExtensionBookmarks(BookmarkStore store, Action<string, JsonArray> fire, Action<string> linkCreated)
    {
        _store = store;
        _fire = fire;
        _linkCreated = linkCreated;
        _saveTimer = new UiTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _saveTimer.Tick += (_, _) => Flush();
        // Program exit: unsaved changes are written at once.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
    }

    // ───────────────────────────── saving ─────────────────────────────

    private readonly UiTimer _saveTimer;
    private bool _dirty;

    /// <summary>An extension edits bookmarks in a batch (import, sync): the file is written once, when the edits have settled.</summary>
    private void SaveSoon()
    {
        _dirty = true;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Write deferred edits (by timer, on exit and on profile closing).</summary>
    public void Flush()
    {
        _saveTimer.Stop();
        if (!_dirty) return;
        _dirty = false;
        _store.Save();
        // Icons for new bookmarks after writing: before that, the bookmark search by address does not see them yet.
        var links = _newLinks.ToList();
        _newLinks.Clear();
        foreach (var url in links) _linkCreated(url);
    }

    private readonly List<string> _newLinks = new();

    public JsonNode? Handle(string method, JsonArray a)
    {
        _index = null; // bookmarks could have been changed outside extensions too: the index is rebuilt on every call
        string Arg(int i) => a.Count > i ? a[i]?.ToString() ?? "" : "";
        JsonObject Obj(int i) => a.Count > i && a[i] is JsonObject o ? o : new JsonObject();
        switch (method)
        {
            case "get":
            {
                var list = new JsonArray();
                foreach (var id in a.Count > 0 && a[0] is JsonArray ids ? ids.Select(x => x?.ToString() ?? "") : [Arg(0)])
                    list.Add(NodeJson(id, deep: false) ?? throw new InvalidOperationException("Can't find bookmark for id."));
                return list;
            }
            case "getChildren":
                return new JsonArray(Children(Arg(0)).Select(c => (JsonNode?)c).ToArray());
            case "getSubTree":
                return new JsonArray(NodeJson(Arg(0), deep: true) ?? throw new InvalidOperationException("Can't find bookmark for id."));
            case "getTree":
                return new JsonArray(NodeJson(Root, deep: true));
            case "getRecent":
            {
                var n = a.Count > 0 && a[0]?.GetValueKind() == JsonValueKind.Number ? a[0]!.GetValue<int>() : 10;
                // Bookmarks have no added dates: the last in traversal order (new ones are usually at the end of folders).
                var links = BookmarkStore.Walk(_store.Bar).Where(x => !x.IsFolder).Reverse().Take(Math.Max(1, n));
                return new JsonArray(links.Select(x => (JsonNode?)Json(x, ParentId(x), IndexOf(x), false)).ToArray());
            }
            case "search":
                return Search(Obj(0));
            case "create":
                return Create(Obj(0));
            case "move":
                return Move(Arg(0), Obj(1));
            case "update":
                return Update(Arg(0), Obj(1));
            case "remove":
            case "removeTree":
                Remove(Arg(0), method == "removeTree");
                return null;
            default:
                throw new NotSupportedException("bookmarks." + method);
        }
    }

    // ───────────────────────────── tree ─────────────────────────────

    /// <summary>Id → bookmark and bookmark → (folder, position): one tree traversal per call instead of one per bookmark.</summary>
    private sealed class TreeIndex
    {
        public readonly Dictionary<string, BookmarkNode> ById = new();
        public readonly Dictionary<BookmarkNode, (string Parent, int Index)> Where = new(ReferenceEqualityComparer.Instance);
    }

    private TreeIndex? _index;

    private TreeIndex Index()
    {
        if (_index != null) return _index;
        var ix = new TreeIndex();
        void Add(List<BookmarkNode> list, string parent)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var n = list[i];
                ix.ById.TryAdd(n.Id, n);
                ix.Where.TryAdd(n, (parent, i));
                if (n.Children != null) Add(n.Children, n.Id);
            }
        }
        Add(_store.Bar, BarId);
        return _index = ix;
    }

    /// <summary>The tree changed: the index is stale.</summary>
    private void Changed() => _index = null;

    private BookmarkNode? Find(string id) => Index().ById.GetValueOrDefault(id);

    private string ParentId(BookmarkNode node) => Index().Where.TryGetValue(node, out var w) ? w.Parent : BarId;

    private int IndexOf(BookmarkNode node) => Index().Where.TryGetValue(node, out var w) ? w.Index : 0;

    /// <summary>List of folder children by id (the bar is "1"); null: no such folder.</summary>
    private List<BookmarkNode>? ListOf(string id)
    {
        if (id is BarId or OtherId) return _store.Bar;
        var folder = Find(id);
        if (folder == null || !folder.IsFolder) return null;
        return folder.Children ??= new();
    }

    private JsonObject Json(BookmarkNode n, string parentId, int index, bool deep)
    {
        var o = new JsonObject
        {
            ["id"] = n.Id, ["parentId"] = parentId, ["index"] = index, ["title"] = n.Title,
            ["dateAdded"] = 0, ["syncing"] = false,
        };
        if (!n.IsFolder) o["url"] = n.Url;
        else
        {
            o["dateGroupModified"] = 0;
            if (deep)
            {
                var kids = new JsonArray();
                var list = n.Children ?? new();
                for (var i = 0; i < list.Count; i++) kids.Add(Json(list[i], n.Id, i, true));
                o["children"] = kids;
            }
        }
        return o;
    }

    private JsonObject Special(string id, string title, string parent, int index, IReadOnlyList<BookmarkNode> items, bool deep)
    {
        var o = new JsonObject { ["id"] = id, ["title"] = title, ["dateAdded"] = 0, ["dateGroupModified"] = 0, ["syncing"] = false };
        if (id != Root) { o["parentId"] = parent; o["index"] = index; o["folderType"] = id == BarId ? "bookmarks-bar" : "other"; }
        if (deep)
        {
            var kids = new JsonArray();
            for (var i = 0; i < items.Count; i++) kids.Add(Json(items[i], id, i, true));
            o["children"] = kids;
        }
        return o;
    }

    private JsonObject? NodeJson(string id, bool deep)
    {
        switch (id)
        {
            case Root:
            {
                var o = Special(Root, "", "", 0, [], false);
                if (deep) o["children"] = new JsonArray(Special(BarId, L.T("bookmarks.bar_folder"), Root, 0, _store.Bar, true), Special(OtherId, L.T("bookmarks.other_folder"), Root, 1, [], true));
                return o;
            }
            case BarId: return Special(BarId, L.T("bookmarks.bar_folder"), Root, 0, _store.Bar, deep);
            case OtherId: return Special(OtherId, L.T("bookmarks.other_folder"), Root, 1, [], deep);
        }
        var n = Find(id);
        return n == null ? null : Json(n, ParentId(n), IndexOf(n), deep);
    }

    private IEnumerable<JsonObject> Children(string id)
    {
        if (id == Root) return [Special(BarId, L.T("bookmarks.bar_folder"), Root, 0, _store.Bar, false), Special(OtherId, L.T("bookmarks.other_folder"), Root, 1, [], false)];
        if (id == OtherId) return [];
        var list = ListOf(id) ?? throw new InvalidOperationException("Can't find parent bookmark for id.");
        return list.Select((n, i) => Json(n, id == BarId ? BarId : id, i, false));
    }

    // ───────────────────────────── search and editing ─────────────────────────────

    private JsonArray Search(JsonObject q)
    {
        var text = q["query"]?.ToString();
        var url = q["url"]?.ToString();
        var title = q["title"]?.ToString();
        var words = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var result = new JsonArray();
        foreach (var n in BookmarkStore.Walk(_store.Bar))
        {
            if (url != null && (n.IsFolder || !string.Equals(n.Url, url, StringComparison.Ordinal))) continue;
            if (title != null && n.Title != title) continue;
            if (words.Length > 0 && !words.All(w => n.Title.Contains(w, StringComparison.CurrentCultureIgnoreCase)
                                                  || (n.Url?.Contains(w, StringComparison.OrdinalIgnoreCase) ?? false))) continue;
            result.Add(Json(n, ParentId(n), IndexOf(n), false));
        }
        return result;
    }

    private JsonObject Create(JsonObject o)
    {
        var parentId = o["parentId"]?.ToString() ?? OtherId; // as in Chrome: without parentId, to "Other bookmarks" (for us, the bar)
        var list = ListOf(parentId) ?? throw new InvalidOperationException("Can't find parent bookmark for id.");
        var url = o["url"]?.ToString();
        var node = url is { Length: > 0 }
            ? BookmarkNode.Link(o["title"]?.ToString() ?? url, url)
            : BookmarkNode.Folder(o["title"]?.ToString() ?? "", new());
        var index = o["index"]?.GetValueKind() == JsonValueKind.Number ? Math.Clamp(o["index"]!.GetValue<int>(), 0, list.Count) : list.Count;
        list.Insert(index, node);
        Changed();
        SaveSoon();
        if (!node.IsFolder) _newLinks.Add(node.Url!);
        var json = Json(node, parentId == OtherId ? BarId : parentId, index, false);
        _fire("onCreated", new JsonArray(node.Id, json.DeepClone()));
        return json;
    }

    private JsonObject Move(string id, JsonObject o)
    {
        var node = Find(id) ?? throw new InvalidOperationException("Can't find bookmark for id.");
        var oldParent = ParentId(node);
        var oldIndex = IndexOf(node);
        var parentId = o["parentId"]?.ToString() ?? oldParent;
        var target = ListOf(parentId) ?? throw new InvalidOperationException("Can't find parent bookmark for id.");
        var index = o["index"]?.GetValueKind() == JsonValueKind.Number ? o["index"]!.GetValue<int>() : target.Count;
        _store.Move(node, target, index);
        Changed();
        if (_dirty) Flush(); // Move has already saved the whole tree: hand icons to new bookmarks while at it
        var newParent = ParentId(node);
        var newIndex = IndexOf(node);
        _fire("onMoved", new JsonArray(node.Id, new JsonObject { ["parentId"] = newParent, ["index"] = newIndex, ["oldParentId"] = oldParent, ["oldIndex"] = oldIndex }));
        return Json(node, newParent, newIndex, false);
    }

    private JsonObject Update(string id, JsonObject o)
    {
        var node = Find(id) ?? throw new InvalidOperationException("Can't find bookmark for id.");
        if (o["title"]?.ToString() is { } t) node.Title = t;
        if (!node.IsFolder && o["url"]?.ToString() is { Length: > 0 } u) node.Url = u;
        SaveSoon();
        var info = new JsonObject { ["title"] = node.Title };
        if (!node.IsFolder) info["url"] = node.Url;
        _fire("onChanged", new JsonArray(node.Id, info));
        return Json(node, ParentId(node), IndexOf(node), false);
    }

    private void Remove(string id, bool tree)
    {
        if (id is Root or BarId or OtherId) throw new InvalidOperationException("Can't modify the root bookmark folders.");
        var node = Find(id) ?? throw new InvalidOperationException("Can't find bookmark for id.");
        if (!tree && node.Children is { Count: > 0 }) throw new InvalidOperationException("Can't remove non-empty folder (use recursive to force).");
        var parent = ParentId(node);
        var index = IndexOf(node);
        var json = Json(node, parent, index, true);
        _store.Remove(node);
        Changed();
        if (_dirty) Flush(); // Remove has already saved the whole tree: hand icons to new bookmarks while at it
        _fire("onRemoved", new JsonArray(id, new JsonObject { ["parentId"] = parent, ["index"] = index, ["node"] = json }));
    }
}
