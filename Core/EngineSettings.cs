using System.IO;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// An engine setting that is not among its arguments: "continue running in the background" off. With it on, an extension with the "background" permission
/// keeps the engine alive after all pages (and the whole program) are closed, and Windows announces a new background app. For a password-protected profile
/// this would mean that its folder stays unpacked (docs/ARCHITECTURE.md, item 73). The permission itself is also removed from extensions
/// (<see cref="ExtensionPackage.DropBackground"/>), this is here in case an old copy remained in the folder.
/// </summary>
public static class EngineSettings
{
    /// <summary>
    /// Adds the setting to the engine folder's "Local State", changing nothing else there: the key that encrypts cookies is in the same file. On failure the file
    /// stays as it was. If the engine of this folder is still running, nothing is done: it would rewrite the file its own way.
    /// </summary>
    /// <returns>The setting is in the file.</returns>
    public static bool StayOutOfBackground(string folder)
    {
        var dir = Path.Combine(folder, "EBWebView");
        var file = Path.Combine(dir, "Local State");
        var fresh = file + ".mybrowser";
        try
        {
            if (!EngineFolders.WaitReleased(folder, TimeSpan.Zero)) return false;
            JsonObject state;
            if (File.Exists(file))
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject read) return false; // corrupt, the engine will deal with it itself
                state = read;
            }
            else state = new JsonObject();
            if (state["background_mode"] is not JsonObject mode) state["background_mode"] = mode = new JsonObject();
            if (mode["enabled"] is JsonValue on && on.TryGetValue<bool>(out var enabled) && !enabled) return true;
            mode["enabled"] = false;
            Directory.CreateDirectory(dir);
            using (var stream = new FileStream(fresh, FileMode.Create, FileAccess.Write))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(state.ToJsonString()));
                stream.Flush(flushToDisk: true); // if power is lost, either the old file or the whole new one is in place
            }
            File.Move(fresh, file, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            Journal.Log(ex);
            try { File.Delete(fresh); } catch { /* an extra file will remain */ }
            return false;
        }
    }
}
