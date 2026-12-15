namespace MyBrowser;

// Синхронизация закладок с другим браузером (расширение D!EMONIC | MyBrowser Sync): сверка деревьев.
// Здесь только расчёт, без сети и файлов — его зовёт BookmarkSync.

/// <summary>Закладка или папка в браузере, с которым синхронизируемся (id — его собственный).</summary>
public sealed class SyncRemoteNode
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>null — папка.</summary>
    public string? Url { get; set; }
    public List<SyncRemoteNode>? Children { get; set; }
}

/// <summary>Панель закладок и «Другие закладки» того браузера.</summary>
public sealed class SyncRemoteTree
{
    public SyncRemoteNode? Bar { get; set; }
    public SyncRemoteNode? Other { get; set; }
}

/// <summary>Узел последнего согласованного состояния: наш id, id в том браузере, родитель (наш id), место, название, адрес.</summary>
public sealed class SyncBaseNode
{
    public string L { get; set; } = "";
    public string R { get; set; } = "";
    public string P { get; set; } = "";
    public int I { get; set; }
    public string T { get; set; } = "";
    public string? U { get; set; }
    public bool F { get; set; }
}

/// <summary>
/// Последнее согласованное состояние (база трёхсторонней сверки): с ним сравниваются обе стороны, чтобы понять,
/// кто что поменял, пока их не сверяли.
/// </summary>
public sealed class SyncBase
{
    public string BarRemoteId { get; set; } = "";
    public string? OtherRemoteId { get; set; }
    /// <summary>Наша папка «Другие закладки» (ей соответствуют «Другие закладки» того браузера).</summary>
    public string? OtherLocalId { get; set; }
    public List<SyncBaseNode> Nodes { get; set; } = new();
}

/// <summary>Правка для того браузера: create / move / update / remove.</summary>
public sealed class SyncOp
{
    public string Op { get; set; } = "";
    /// <summary>У create — наш id: по нему расширение вернёт id созданной закладки.</summary>
    public string? Key { get; set; }
    public string? Id { get; set; }
    /// <summary>Id родителя в том браузере или «tmp:&lt;наш id&gt;» — папка, созданная этой же пачкой.</summary>
    public string? Parent { get; set; }
    public int? Index { get; set; }
    public string? Title { get; set; }
    public string? Url { get; set; }
}

public sealed class SyncMergeResult
{
    public List<BookmarkNode> Bar { get; init; } = new();
    public bool LocalChanged { get; init; }
    public List<SyncOp> Ops { get; init; } = new();
    /// <summary>Новая база; у созданных в том браузере вместо id — «tmp:&lt;наш id&gt;» (Resolve подставит настоящие).</summary>
    public SyncBase Base { get; init; } = new();
}

/// <summary>
/// Трёхсторонняя сверка закладок: наши (панель), того браузера (панель + «Другие закладки») и база — состояние после
/// прошлой сверки. Правила:
/// <list type="bullet">
/// <item>удалено на одной стороне — удаляется и на другой (вложенное в удалённую папку новое — переезжает к ближайшей уцелевшей папке);</item>
/// <item>название, адрес, папка: поменяли у нас — берём наше, иначе — их;</item>
/// <item>порядок в папке: переставили у нас — наш, иначе — их; новое встаёт за своим соседом;</item>
/// <item>новые с обеих сторон, одинаковые (та же папка и адрес, у папок — название), склеиваются, а не удваиваются
/// (так при первом включении закладки объединяются без дублей);</item>
/// <item>«Другие закладки» того браузера — наша папка «Другие закладки» (появляется, когда там что-то есть).</item>
/// </list>
/// </summary>
public static class BookmarkSyncMerge
{
    public const string BarKey = "#bar";
    public const string OtherTitle = "Другие закладки";
    public const string TempPrefix = "tmp:";
    /// <summary>Закладка, которую тот браузер не принял (например, адрес ему не по вкусу): живёт только у нас.</summary>
    public const string LocalOnlyPrefix = "x:";

    private sealed class Info
    {
        public string Id = "";
        public string Parent = "";
        public string Title = "";
        public string? Url;
        public bool Folder;
        public Info Clone() => (Info)MemberwiseClone();
    }

    public static SyncMergeResult Merge(List<BookmarkNode> bar, SyncRemoteTree remote, SyncBase? baseState)
    {
        var remoteBar = remote.Bar ?? throw new ArgumentException("Нет панели закладок.");
        if (baseState != null && (baseState.BarRemoteId != remoteBar.Id
                                  || (baseState.OtherRemoteId != null && remote.Other != null && baseState.OtherRemoteId != remote.Other.Id)))
            baseState = null; // другой браузер или профиль — сверяем как в первый раз

        // ── наши закладки ──
        var local = new Dictionary<string, Info>();
        var localKids = new Dictionary<string, List<string>>();
        var objs = new Dictionary<string, BookmarkNode>();
        void WalkLocal(List<BookmarkNode> list, string parent)
        {
            var kids = localKids[parent] = new();
            foreach (var n in list)
            {
                if (string.IsNullOrEmpty(n.Id) || n.Id.StartsWith('#') || objs.ContainsKey(n.Id)) n.Id = Guid.NewGuid().ToString("N");
                objs[n.Id] = n;
                kids.Add(n.Id);
                local[n.Id] = new Info { Id = n.Id, Parent = parent, Title = n.Title ?? "", Url = n.Url, Folder = n.IsFolder };
                if (n.IsFolder) WalkLocal(n.Children ??= new(), n.Id);
            }
        }
        WalkLocal(bar, BarKey);

        // ── база ──
        var baseInfo = new Dictionary<string, Info>();
        var baseKids = new Dictionary<string, List<string>>();
        var pairs = new Dictionary<string, string>();
        var rev = new Dictionary<string, string>();
        if (baseState != null)
            foreach (var b in baseState.Nodes.OrderBy(b => b.I))
            {
                if (b.L.Length == 0 || baseInfo.ContainsKey(b.L) || rev.ContainsKey(b.R)) continue;
                baseInfo[b.L] = new Info { Id = b.L, Parent = b.P, Title = b.T, Url = b.U, Folder = b.F };
                pairs[b.L] = b.R;
                rev[b.R] = b.L;
                (baseKids.TryGetValue(b.P, out var l) ? l : baseKids[b.P] = new()).Add(b.L);
            }

        // ── тот браузер (в наших id; новым — новые id) ──
        var rem = new Dictionary<string, Info>();
        var remKids = new Dictionary<string, List<string>>();
        var remoteIdOf = new Dictionary<string, string>();
        var remoteNodes = new Dictionary<string, SyncRemoteNode>();
        var newRemote = new HashSet<string>();
        string KeyOf(string rid)
        {
            if (rev.TryGetValue(rid, out var l)) return l;
            var k = Guid.NewGuid().ToString("N");
            newRemote.Add(k);
            rev[rid] = k;
            return k;
        }
        void WalkRemote(SyncRemoteNode folder, string key)
        {
            var kids = remKids[key] = new();
            foreach (var c in folder.Children ?? [])
            {
                if (string.IsNullOrEmpty(c.Id) || remoteNodes.ContainsKey(c.Id)) continue;
                remoteNodes[c.Id] = c;
                var k = KeyOf(c.Id);
                if (rem.ContainsKey(k)) continue;
                remoteIdOf[k] = c.Id;
                kids.Add(k);
                var folderNode = c.Url == null;
                rem[k] = new Info { Id = k, Parent = key, Title = c.Title ?? "", Url = c.Url, Folder = folderNode };
                if (folderNode) WalkRemote(c, k);
            }
        }
        remoteIdOf[BarKey] = remoteBar.Id;
        WalkRemote(remoteBar, BarKey);

        string? otherKey = null;
        var newOtherKey = Guid.NewGuid().ToString("N");
        if (remote.Other is { } remoteOther)
        {
            // Наша папка «Другие закладки» уцелела — она и есть их «Другие закладки»; удалили — заведём новую, если там что-то останется.
            otherKey = rev.TryGetValue(remoteOther.Id, out var ol) && local.ContainsKey(ol) && baseInfo.ContainsKey(ol) ? ol : newOtherKey;
            remoteIdOf[otherKey] = remoteOther.Id;
            rem[otherKey] = otherKey == newOtherKey
                ? new Info { Id = otherKey, Parent = BarKey, Title = OtherTitle, Folder = true }
                : baseInfo[otherKey].Clone(); // у корня того браузера нет своего места и названия — решает наша сторона
            WalkRemote(remoteOther, otherKey);
        }

        // Не принятые тем браузером — для сверки «есть там как были».
        foreach (var (l, r) in pairs)
            if (r.StartsWith(LocalOnlyPrefix) && !rem.ContainsKey(l)) rem[l] = baseInfo[l].Clone();

        // ── что уцелело и с какими свойствами ──
        var merged = new Dictionary<string, Info>();
        var pairOut = new Dictionary<string, string>();
        foreach (var (id, b) in baseInfo)
        {
            if (!local.TryGetValue(id, out var l) || !rem.TryGetValue(id, out var r)) continue;
            merged[id] = new Info
            {
                Id = id,
                Folder = l.Folder,
                Title = l.Title != b.Title ? l.Title : r.Title,
                Url = l.Url != b.Url ? l.Url : r.Url,
                Parent = l.Parent != b.Parent ? l.Parent : r.Parent,
            };
            if (remoteIdOf.TryGetValue(id, out var rid)) pairOut[id] = rid;
            else if (pairs[id].StartsWith(LocalOnlyPrefix)) pairOut[id] = pairs[id];
        }
        var newLocal = local.Keys.Where(k => !baseInfo.ContainsKey(k)).ToHashSet();
        foreach (var id in newLocal) merged[id] = local[id].Clone();

        // ── новые с той стороны: одинаковые с нашими новыми склеиваются ──
        var alias = new Dictionary<string, string>();
        string A(string id) => alias.TryGetValue(id, out var a) ? a : id;
        var claimed = new HashSet<string>();

        if (otherKey == newOtherKey)
        {
            var mine = (localKids.GetValueOrDefault(BarKey) ?? []).FirstOrDefault(c => newLocal.Contains(c) && local[c].Folder
                && string.Equals(local[c].Title.Trim(), OtherTitle, StringComparison.OrdinalIgnoreCase));
            if (mine != null)
            {
                alias[newOtherKey] = mine;
                claimed.Add(mine);
                pairOut[mine] = remote.Other!.Id;
            }
            else merged[newOtherKey] = rem[newOtherKey].Clone();
        }

        void Dedup(string parentKey)
        {
            if (!remKids.TryGetValue(parentKey, out var kids)) return;
            foreach (var k in kids)
            {
                if (newRemote.Contains(k))
                {
                    var r = rem[k];
                    var p = A(r.Parent);
                    var match = (localKids.GetValueOrDefault(p) ?? []).FirstOrDefault(c =>
                        newLocal.Contains(c) && !claimed.Contains(c) && local[c].Folder == r.Folder
                        && (r.Folder
                            ? string.Equals(local[c].Title.Trim(), r.Title.Trim(), StringComparison.OrdinalIgnoreCase)
                            : BookmarkStore.Key(local[c].Url!) == BookmarkStore.Key(r.Url!)));
                    if (match != null)
                    {
                        alias[k] = match;
                        claimed.Add(match);
                        pairOut[match] = remoteIdOf[k];
                    }
                    else
                    {
                        merged[k] = r.Clone();
                        pairOut[k] = remoteIdOf[k];
                    }
                }
                if (rem[k].Folder) Dedup(k);
            }
        }
        Dedup(BarKey);
        if (otherKey != null) Dedup(otherKey);

        // ── родители: склеенные — по склейке, удалённые — ближайшая уцелевшая папка, без петель ──
        string Surviving(string p)
        {
            for (var guard = 0; guard < 10000 && p != BarKey && !merged.ContainsKey(p); guard++)
            {
                var next = rem.TryGetValue(p, out var r) ? r.Parent
                    : local.TryGetValue(p, out var l) ? l.Parent
                    : baseInfo.TryGetValue(p, out var b) ? b.Parent : BarKey;
                p = A(next);
            }
            return p == BarKey || (merged.TryGetValue(p, out var m) && m.Folder) ? p : BarKey;
        }
        foreach (var m in merged.Values) m.Parent = Surviving(A(m.Parent));
        foreach (var m in merged.Values)
        {
            var seen = new HashSet<string>();
            for (var p = m.Parent; p != BarKey && seen.Add(p); p = merged[p].Parent)
                if (p == m.Id) { m.Parent = BarKey; break; }
        }

        // Новая папка «Другие закладки» нужна, только если в ней что-то есть.
        if (merged.ContainsKey(newOtherKey))
        {
            if (merged.Values.Any(m => m.Parent == newOtherKey)) pairOut[newOtherKey] = remote.Other!.Id;
            else merged.Remove(newOtherKey);
        }
        string? otherFinal = otherKey == null ? null : A(otherKey);
        if (otherFinal != null && !merged.ContainsKey(otherFinal)) otherFinal = null;

        // ── порядок в каждой папке ──
        var kidsOf = merged.Values.GroupBy(m => m.Parent).ToDictionary(g => g.Key, g => g.Select(m => m.Id).ToList());
        var aliasesOf = alias.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList());
        var orders = new Dictionary<string, List<string>>();

        List<string> Kids(string p)
        {
            if (orders.TryGetValue(p, out var done)) return done;
            var members = kidsOf.GetValueOrDefault(p) ?? [];
            var set = members.ToHashSet();
            var lo = (localKids.GetValueOrDefault(p) ?? []).Where(set.Contains).ToList();
            var remoteKeys = new List<string> { p };
            if (aliasesOf.TryGetValue(p, out var al)) remoteKeys.AddRange(al);
            var ro = remoteKeys.SelectMany(x => remKids.GetValueOrDefault(x) ?? []).Select(A).Where(set.Contains).Distinct().ToList();
            var bo = (baseKids.GetValueOrDefault(p) ?? []).Where(set.Contains).ToList();
            var loSet = lo.ToHashSet();
            var roSet = ro.ToHashSet();
            var common = bo.Where(x => loSet.Contains(x) && roSet.Contains(x)).ToHashSet();
            var localMoved = !lo.Where(common.Contains).SequenceEqual(bo.Where(common.Contains));
            var primary = localMoved ? lo : ro;
            var secondary = localMoved ? ro : lo;
            var result = new List<string>(primary);
            var placed = result.ToHashSet();
            for (var i = 0; i < secondary.Count; i++)
            {
                var x = secondary[i];
                if (placed.Contains(x)) continue;
                var at = 0;
                for (var j = i - 1; j >= 0; j--)
                    if (placed.Contains(secondary[j])) { at = result.IndexOf(secondary[j]) + 1; break; }
                result.Insert(at, x);
                placed.Add(x);
            }
            foreach (var x in members)
                if (placed.Add(x)) result.Add(x);
            return orders[p] = result;
        }

        // ── наши закладки по итогу ──
        List<BookmarkNode> Build(string p)
        {
            var list = new List<BookmarkNode>();
            foreach (var id in Kids(p))
            {
                var m = merged[id];
                var n = objs.TryGetValue(id, out var o) ? o : new BookmarkNode { Id = id };
                n.Title = m.Title;
                n.Url = m.Folder ? null : m.Url ?? "";
                n.Children = m.Folder ? Build(id) : null;
                list.Add(n);
            }
            return list;
        }
        string LocalSig(string p) => string.Join("|", (localKids.GetValueOrDefault(p) ?? []).Select(id =>
            $"{id}\u0001{local[id].Title}\u0001{local[id].Url}\u0001{(local[id].Folder ? "[" + LocalSig(id) + "]" : "")}"));
        string MergedSig(string p) => string.Join("|", Kids(p).Select(id =>
            $"{id}\u0001{merged[id].Title}\u0001{(merged[id].Folder ? null : merged[id].Url ?? "")}\u0001{(merged[id].Folder ? "[" + MergedSig(id) + "]" : "")}"));
        var localChanged = LocalSig(BarKey) != MergedSig(BarKey);
        var newBar = Build(BarKey);

        // ── правки для того браузера (по шагам, с учётом сдвигов) ──
        var ops = new List<SyncOp>();
        var simParent = new Dictionary<string, string>();
        var simKids = new Dictionary<string, List<string>>();
        void SimWalk(SyncRemoteNode f)
        {
            var l = simKids[f.Id] = new();
            foreach (var c in f.Children ?? [])
            {
                if (string.IsNullOrEmpty(c.Id) || simParent.ContainsKey(c.Id)) continue;
                l.Add(c.Id);
                simParent[c.Id] = f.Id;
                if (c.Url == null) SimWalk(c);
            }
        }
        SimWalk(remoteBar);
        if (remote.Other != null) SimWalk(remote.Other);
        var origParent = new Dictionary<string, string>(simParent);

        string RefOf(string id) => pairOut.TryGetValue(id, out var r) ? r : TempPrefix + id;
        bool LocalOnly(string id) => pairOut.TryGetValue(id, out var r) && r.StartsWith(LocalOnlyPrefix);

        void Emit(string p, string remoteParent)
        {
            var kids = Kids(p).Where(id => id != otherFinal && !LocalOnly(id)).ToList();
            var target = simKids.TryGetValue(remoteParent, out var t) ? t : simKids[remoteParent] = new();
            for (var i = 0; i < kids.Count; i++)
            {
                var id = kids[i];
                var m = merged[id];
                var url = m.Folder ? null : m.Url ?? "";
                if (pairOut.TryGetValue(id, out var rid))
                {
                    var cur = simParent[rid];
                    var curList = simKids[cur];
                    if (cur != remoteParent || curList.IndexOf(rid) != i)
                    {
                        ops.Add(new SyncOp { Op = "move", Id = rid, Parent = remoteParent, Index = i });
                        curList.Remove(rid);
                        target.Insert(Math.Min(i, target.Count), rid);
                        simParent[rid] = remoteParent;
                    }
                    var rn = remoteNodes[rid];
                    if (rn.Title != m.Title || (!m.Folder && rn.Url != url))
                        ops.Add(new SyncOp { Op = "update", Id = rid, Title = m.Title, Url = url });
                }
                else
                {
                    var tmp = TempPrefix + id;
                    ops.Add(new SyncOp { Op = "create", Key = id, Parent = remoteParent, Index = Math.Min(i, target.Count), Title = m.Title, Url = url });
                    target.Insert(Math.Min(i, target.Count), tmp);
                    simParent[tmp] = remoteParent;
                    if (m.Folder) simKids[tmp] = new();
                }
                if (m.Folder) Emit(id, RefOf(id));
            }
        }
        Emit(BarKey, remoteBar.Id);
        if (otherFinal != null) Emit(otherFinal, remote.Other!.Id);

        var kept = pairOut.Values.ToHashSet();
        foreach (var (rid, parent) in origParent)
        {
            if (kept.Contains(rid)) continue;
            var covered = false;
            for (var p = parent; origParent.TryGetValue(p, out var pp); p = pp)
                if (!kept.Contains(p)) { covered = true; break; }
            if (!covered) ops.Add(new SyncOp { Op = "remove", Id = rid });
        }

        // ── новая база ──
        var nodes = new List<SyncBaseNode>();
        void Record(string p)
        {
            var kids = Kids(p);
            for (var i = 0; i < kids.Count; i++)
            {
                var m = merged[kids[i]];
                nodes.Add(new SyncBaseNode
                {
                    L = m.Id, R = RefOf(m.Id), P = p, I = i, T = m.Title,
                    U = m.Folder ? null : m.Url ?? "", F = m.Folder,
                });
                if (m.Folder) Record(m.Id);
            }
        }
        Record(BarKey);

        return new SyncMergeResult
        {
            Bar = newBar,
            LocalChanged = localChanged,
            Ops = ops,
            Base = new SyncBase
            {
                BarRemoteId = remoteBar.Id,
                OtherRemoteId = remote.Other?.Id,
                OtherLocalId = otherFinal,
                Nodes = nodes,
            },
        };
    }

    /// <summary>
    /// Подставляет в базу id закладок, созданных тем браузером. Не созданные (браузер отказал) остаются только у нас —
    /// их больше не пытаемся туда отправить.
    /// </summary>
    public static void Resolve(SyncBase state, IReadOnlyDictionary<string, string> created)
    {
        foreach (var n in state.Nodes)
            if (n.R.StartsWith(TempPrefix))
                n.R = created.TryGetValue(n.R[TempPrefix.Length..], out var id) ? id : LocalOnlyPrefix + n.L;
    }
}
