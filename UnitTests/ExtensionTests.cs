using System.IO.Compression;
using System.Security.Cryptography;

namespace MyBrowser.UnitTests;

public class ExtensionTests
{
    private static byte[] Zip(params (string Name, string Text)[] files)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, text) in files)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(text);
            }
        return ms.ToArray();
    }

    private static byte[] Field(int number, byte[] data)
    {
        static IEnumerable<byte> Varint(int v) { for (; v >= 0x80; v >>= 7) yield return (byte)(v | 0x80); yield return (byte)v; }
        return [.. Varint(number << 3 | 2), .. Varint(data.Length), .. data];
    }

    private static byte[] Crx3(byte[] zip, params byte[][] keys)
    {
        var header = keys.SelectMany(k => Field(2, [.. Field(1, k), .. Field(2, [9, 9])])).Concat(Field(10000, Field(1, SHA256.HashData(keys[^1])[..16]))).ToArray();
        return [.. "Cr24"u8, .. BitConverter.GetBytes(3), .. BitConverter.GetBytes(header.Length), .. header, .. zip];
    }

    [Fact]
    public void Id_расширения_как_у_Chrome()
    {
        Assert.Equal("cmpcenlkfplakdaocgoidlckmfljocjo", ExtensionPackage.IdFromKey("hello"u8.ToArray()));
        Assert.True(ExtensionPackage.IsValidId("cmpcenlkfplakdaocgoidlckmfljocjo"));
        Assert.False(ExtensionPackage.IsValidId("../../../../../../windows/system3"));
        Assert.False(ExtensionPackage.IsValidId(null));
    }

    [Fact]
    public void Пакет_CRX_обеих_версий()
    {
        byte[] zip = [1, 2, 3], store = new byte[300], own = [7, 7, 7];
        // У пакета из магазина подписей две: магазина и самого расширения — нужен ключ, который подходит к id.
        var (key, body) = ExtensionPackage.ParseCrx(Crx3(zip, store, own));
        Assert.Equal(own, key);
        Assert.Equal(zip, body);
        (key, body) = ExtensionPackage.ParseCrx([.. "Cr24"u8, .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(3), .. BitConverter.GetBytes(2), .. own, 0, 0, .. zip]);
        Assert.Equal(own, key);
        Assert.Equal(zip, body);
        Assert.Throws<InvalidDataException>(() => ExtensionPackage.ParseCrx(new byte[50]));
        Assert.Throws<InvalidDataException>(() => ExtensionPackage.ParseCrx("Cr24\u0009\0\0\0\0\0\0\0\0\0\0\0"u8.ToArray()));
    }

    [Fact]
    public void Архив_распаковывается_только_внутрь_папки()
    {
        var target = Path.Combine(TestData.NewFolder(), "in");
        ExtensionPackage.ExtractZip(Zip(("ext/manifest.json", "{}"), ("ext/js/a.js", "a"), ("ext/../вор.js", "x"), ("рядом.txt", "x")), target);
        Assert.Equal(["js/a.js", "manifest.json"], Directory.GetFiles(target, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(target, f).Replace('\\', '/')).Order());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!, "вор.js", SearchOption.AllDirectories));
    }

    [Fact]
    public void Сведения_из_манифеста_на_русском()
    {
        var folder = TestData.NewFolder();
        TestData.WriteText(folder, "manifest.json", """
            { // пояснение
              "manifest_version": 3, "name": "__MSG_name__", "description": "__MSG_about__", "version": "1.2", "default_locale": "en",
              "icons": {"16": "16.png", "48": "48.png", "128": "128.png"}, "action": {"default_popup": "p.html"},
              "options_ui": {"page": "o.html", "open_in_tab": true}, }
            """);
        TestData.WriteText(folder, "_locales/en/messages.json", """{"name":{"message":"Name"},"about":{"message":"About"}}""");
        TestData.WriteText(folder, "_locales/ru/messages.json", """{"NAME":{"message":"Имя"}}""");
        var info = ExtensionPackage.ReadInfo(folder);
        Assert.Equal(("Имя", "About", "1.2", "p.html", "o.html", true), (info.Name, info.Description, info.Version, info.ActionPopup, info.OptionsPage, info.OptionsInTab));
        Assert.Equal(("48.png", "128.png"), (info.IconPath(32), info.IconPath(500)));
    }

    [Theory]
    [InlineData("1.10", "1.9", 1)]
    [InlineData("1.0", "1", 0)]
    [InlineData("1.2.3", "1.2.4", -1)]
    public void Сравнение_версий(string a, string b, int expected) => Assert.Equal(expected, Math.Sign(ExtensionLibrary.CompareVersions(a, b)));

    [Fact]
    public void Права_простыми_словами()
    {
        Assert.Equal(["Читать и изменять данные на сайтах: a.ru, b.ru", "Читать и изменять закладки"],
            PermissionText.Describe("""{"permissions":["bookmarks","storage"],"host_permissions":["*://*.a.ru/*"],"content_scripts":[{"matches":["https://b.ru/*"]}]}"""));
        Assert.Equal("Читать и изменять данные на всех сайтах", PermissionText.Describe("""{"optional_host_permissions":["<all_urls>"]}""")[0]);
        Assert.Empty(PermissionText.Describe("{}"));
        Assert.Equal(["Не удалось прочитать список прав"], PermissionText.Describe("{"));
    }

    [Fact]
    public void Разрешение_работать_в_фоне_убирается_а_остальное_в_расширении_прежнее()
    {
        var source = TestData.NewFolder();
        TestData.WriteText(source, "manifest.json", """{"manifest_version":3,"name":"Фон","version":"1.0","permissions":["alarms","background","storage"],"optional_permissions":["background","tabs"],"background":{"service_worker":"bg.js"}}""");
        TestData.WriteText(source, "bg.js", "1");
        var entry = ExtensionLibrary.InstallFolder(source, ExtensionSource.Unpacked, source);
        var manifest = ExtensionPackage.ReadManifestJson(ExtensionLibrary.PathOf(entry));
        Assert.Equal("""["alarms","storage","tabs"]""", manifest["permissions"]!.ToJsonString());
        Assert.NotNull(manifest["background"]!["service_worker"]); // это не разрешение, а сам service worker
        ExtensionLibrary.Remove(entry.Id);
    }

    [Fact]
    public void Из_поставленных_раньше_копий_переписывается_только_та_где_есть_разрешение_работать_в_фоне()
    {
        ExtensionEntry Install(string name)
        {
            var source = TestData.NewFolder();
            TestData.WriteText(source, "manifest.json", $$"""{"manifest_version":3,"name":"{{name}}","version":"1.0","permissions":["storage"]}""");
            return ExtensionLibrary.InstallFolder(source, ExtensionSource.Unpacked, source);
        }
        var (id, other) = (Install("Фон").Id, Install("Обычное").Id);
        var before = ExtensionLibrary.PathOf(ExtensionLibrary.Find(id)!);
        var untouched = ExtensionLibrary.PathOf(ExtensionLibrary.Find(other)!);
        var old = ExtensionPackage.ReadManifestJson(before);
        ((System.Text.Json.Nodes.JsonArray)old["permissions"]!).Add("background");
        File.WriteAllText(Path.Combine(before, "manifest.json"), old.ToJsonString());

        Assert.True(ExtensionLibrary.UpgradeShims());
        var after = ExtensionLibrary.PathOf(ExtensionLibrary.Find(id)!);
        Assert.NotEqual(before, after); // новая папка — движок перезагрузит расширение
        var manifest = ExtensionPackage.ReadManifestJson(after);
        Assert.Equal("""["storage"]""", manifest["permissions"]!.ToJsonString());
        Assert.Equal(old["key"]!.ToString(), manifest["key"]!.ToString()); // тот же id — те же данные
        Assert.Equal(untouched, ExtensionLibrary.PathOf(ExtensionLibrary.Find(other)!));
        Assert.False(ExtensionLibrary.UpgradeShims());
        ExtensionLibrary.Remove(id);
        ExtensionLibrary.Remove(other);
    }

    [Fact]
    public void Список_расширений_записывается_и_читается_обратно()
    {
        ExtensionListFile.Item[] items =
        [
            new("uBlock | Origin", "1.60.0", true, "cjpalhdlnbpafiamejdnhcphjbkeiagm", null),
            new("Тёмная тема", "4.9", false, "eimadpbcbfnmbkopoojfekhnkhdbieeh", null),
            new("Моё", "0.1", true, null, @"C:\Мои расширения\one"),
        ];
        var text = ExtensionListFile.Write(items, new DateTime(2026, 12, 28));
        Assert.Contains("https://chromewebstore.google.com/detail/cjpalhdlnbpafiamejdnhcphjbkeiagm", text);
        var back = ExtensionListFile.Read(text);
        Assert.Equal(items, back.Items);
        Assert.Equal(0, back.Unread);
    }

    [Fact]
    public void Список_расширений_набранный_руками()
    {
        var back = ExtensionListFile.Read("""
            # пояснение
            https://chromewebstore.google.com/detail/ublock-origin/cjpalhdlnbpafiamejdnhcphjbkeiagm?hl=ru
            Dark Reader https://chrome.google.com/webstore/detail/eimadpbcbfnmbkopoojfekhnkhdbieeh

            cjpalhdlnbpafiamejdnhcphjbkeiagm
            просто текст
            \\сервер\папка
            abcdefghijklmnopabcdefghijklmnopabc
            """);
        Assert.Equal([("cjpalhdlnbpafiamejdnhcphjbkeiagm", "cjpalhdlnbpafiamejdnhcphjbkeiagm", true), ("Dark Reader", "eimadpbcbfnmbkopoojfekhnkhdbieeh", true)],
            back.Items.Select(i => (i.Name, i.Id!, i.Enabled)));
        Assert.Equal(3, back.Unread); // текст, сетевая папка и слишком длинный id
    }

    [Fact]
    public void Распакованное_из_списка_ставится_и_узнаётся_по_папке()
    {
        var source = TestData.NewFolder();
        TestData.WriteText(source, "manifest.json", """{"manifest_version":3,"name":"Своё","version":"1.0"}""");
        var item = ExtensionListFile.Read($"Своё | 1.0 | выключено | {source}\\").Items.Single();
        Assert.False(item.Enabled);
        Assert.Null(ExtensionListFile.Installed(item));
        var entry = ExtensionListFile.InstallAsync(item).GetAwaiter().GetResult();
        Assert.Equal(entry.Id, ExtensionListFile.Installed(item)?.Id);
        ExtensionLibrary.Remove(entry.Id);
    }

    [Fact]
    public void Установка_обновление_и_удаление()
    {
        var source = TestData.NewFolder();
        TestData.WriteText(source, "manifest.json", """{"manifest_version":3,"name":"Проба","version":"1.0","background":{"service_worker":"js/bg.js"},"optional_permissions":["tabs"],"update_url":"https://a.ru/"}""");
        TestData.WriteText(source, "js/bg.js", "1");
        TestData.WriteText(source, "popup.html", "<html><head></head></html>");
        TestData.WriteText(source, ".git/config", "x");
        var before = File.ReadAllText(Path.Combine(source, "manifest.json"));

        var entry = ExtensionLibrary.InstallFolder(source, ExtensionSource.Unpacked, source);
        var (id, copy) = (entry.Id, ExtensionLibrary.PathOf(entry));
        Assert.StartsWith(TestData.Root, copy);
        Assert.Equal(before, File.ReadAllText(Path.Combine(source, "manifest.json"))); // папка разработчика не меняется
        var manifest = ExtensionPackage.ReadManifestJson(copy);
        Assert.Null(manifest["update_url"]);
        Assert.Equal("""["tabs"]""", manifest["permissions"]!.ToJsonString());
        var worker = File.ReadAllText(Path.Combine(copy, manifest["background"]!["service_worker"]!.ToString()));
        Assert.Contains("shim.js", worker);
        Assert.Contains("./bg.js", worker);
        Assert.Contains("shim.js", File.ReadAllText(Path.Combine(copy, "popup.html")));
        Assert.False(Directory.Exists(Path.Combine(copy, ".git")));

        Assert.False(ExtensionLibrary.RefreshUnpacked(entry));
        TestData.WriteText(source, "js/bg.js", "другое содержимое");
        Assert.True(ExtensionLibrary.RefreshUnpacked(ExtensionLibrary.Find(id)!));
        entry = ExtensionLibrary.Find(id)!;
        Assert.Equal("другое содержимое", File.ReadAllText(Path.Combine(ExtensionLibrary.PathOf(entry), "js/bg.js")));
        Assert.False(Directory.Exists(copy)); // прежняя копия убрана

        ExtensionLibrary.Remove(id);
        Assert.Null(ExtensionLibrary.Find(id));
        Assert.False(Directory.Exists(Path.Combine(ExtensionLibrary.Dir, id)));
    }
}
