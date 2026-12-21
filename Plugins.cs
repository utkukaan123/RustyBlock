using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

static partial class Program
{
    static string PluginFolder { get { return Path.Combine(Dir, "plugins"); } }
    static readonly string[] ConfigExtensions = { ".yml", ".yaml", ".json", ".toml", ".properties", ".conf" };

    static string[] ConfigFiles(string dir)
    {
        return Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => ConfigExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .Select(f => f.Substring(dir.Length + 1)).OrderBy(f => f).ToArray();
    }

    static string InstalledJar(string name)
    {
        if (!Directory.Exists(PluginFolder)) throw new Exception("Plugin file not found.");
        var path = Directory.GetFiles(PluginFolder, "*.jar").FirstOrDefault(f => Path.GetFileName(f) == name);
        if (path == null) throw new Exception("Plugin file not found.");
        return path;
    }

    static string PluginConfigFile(string folder, string file)
    {
        if (!Directory.Exists(PluginFolder)) throw new Exception("Plugin config not found.");
        var dir = Directory.GetDirectories(PluginFolder).FirstOrDefault(d => Path.GetFileName(d) == folder);
        if (dir == null || !ConfigFiles(dir).Contains(file)) throw new Exception("Plugin config not found.");
        return Path.Combine(dir, file);
    }

    static string InstalledPlugins()
    {
        if (!Directory.Exists(PluginFolder)) return Json.Serialize(new { jars = new object[0], folders = new object[0] });
        var jars = Directory.GetFiles(PluginFolder, "*.jar").Select(f => Path.GetFileName(f)).OrderBy(f => f).ToArray();
        var folders = Directory.GetDirectories(PluginFolder).Select(d => new {
            name = Path.GetFileName(d), files = ConfigFiles(d)
        }).OrderBy(d => d.name).ToArray();
        return Json.Serialize(new { jars, folders });
    }

    static void DeleteInstalledPlugin(string jar, bool confirmed)
    {
        if (!confirmed) throw new Exception("Deletion must be confirmed.");
        File.Delete(InstalledJar(jar));
        message = "Plugin deleted.";
    }

    static void SavePluginConfig(string folder, string file, string content)
    {
        if (content == null || content.Length > 1048576) throw new Exception("Config is too large.");
        File.WriteAllText(PluginConfigFile(folder, file), content, new UTF8Encoding(false));
        message = "Plugin config saved.";
    }
    static WebClient PluginClient()
    {
        var client = new WebClient { Encoding = Encoding.UTF8 };
        client.Headers[HttpRequestHeader.UserAgent] = "RustyBlock/2.1 (https://github.com/utkukaan123/RustyBlock)";
        return client;
    }

    static string SearchPlugins(string query, string offsetText, string sort)
    {
        if (query.Length > 100) throw new Exception("Search is too long.");
        int offset;
        if (!int.TryParse(offsetText, out offset) || offset < 0) throw new Exception("Invalid page.");
        if (!new[] { "relevance", "downloads", "follows", "newest", "updated" }.Contains(sort))
            throw new Exception("Invalid page.");
        var facets = Json.Serialize(new[] { new[] { "all_project_types:plugin" } });
        using (var web = PluginClient())
        {
            var result = Json.Deserialize<Dictionary<string, object>>(web.DownloadString(
                "https://api.modrinth.com/v2/search?limit=30&offset=" + offset + "&index=" + sort +
                "&query=" + Uri.EscapeDataString(query) + "&facets=" + Uri.EscapeDataString(facets)));
            return Json.Serialize(new { hits = result["hits"], total_hits = result["total_hits"] });
        }
    }

    static void InstallPlugin(string id)
    {
        if (ServerType != "Paper" || !File.Exists(Jar)) throw new Exception("Plugins require a Paper server.");
        if (!Regex.IsMatch(id ?? "", "^[A-Za-z0-9]{1,32}$")) throw new Exception("Invalid plugin.");
        var version = Convert.ToString(cfg["version"]);
        using (var web = PluginClient())
        {
            var loaders = Uri.EscapeDataString("[\"paper\"]");
            var versions = Uri.EscapeDataString(Json.Serialize(new[] { version }));
            var list = Json.DeserializeObject(web.DownloadString("https://api.modrinth.com/v2/project/" + id +
                "/version?include_changelog=false&loaders=" + loaders + "&game_versions=" + versions));
            var release = ((IEnumerable)list).Cast<object>()
                .Where(v => Convert.ToString(Get(v, "version_type")) == "release")
                .OrderByDescending(v => Convert.ToString(Get(v, "date_published"))).FirstOrDefault();
            if (release == null) throw new Exception("No compatible plugin release.");
            var deps = Get(release, "dependencies") as IEnumerable;
            if (deps != null && deps.Cast<object>().Any(d => Convert.ToString(Get(d, "dependency_type")) == "required"))
                throw new Exception("This plugin requires dependencies. Install them manually first.");
            var files = Get(release, "files") as IEnumerable;
            var file = files == null ? null : files.Cast<object>().Where(f =>
                Convert.ToString(Get(f, "filename")).EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => true.Equals(Get(f, "primary"))).FirstOrDefault();
            if (file == null) throw new Exception("No plugin JAR found.");
            var filename = Path.GetFileName(Convert.ToString(Get(file, "filename")));
            var folder = Path.Combine(Dir, "plugins");
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, filename);
            if (File.Exists(target)) throw new Exception("Plugin file already exists.");
            web.DownloadFile(Convert.ToString(Get(file, "url")), target);
            message = "Plugin installed.";
        }
    }
}
