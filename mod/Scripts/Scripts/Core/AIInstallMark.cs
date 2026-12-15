// The install marker (scene replay S0b, S0a 보고 3: hdr.build is the compiled module id, not the git commit). The
// install (HeadlessSdk.BuildAndInstall) writes install-mark.json into the installed mod folder: the commit, branch,
// whether Assets/AIPlayerSpike had uncommitted changes, the time, and the hash of the installed scripts. The game hashes
// its installed scripts again (once per play, background) and puts the commit into every scene (hdr.code) when the
// hashes agree; "stale:<code>" when the scripts were replaced after the marker (an install that wrote no marker),
// "unmarked" when there is no marker. SourcesHash is copied word for word into HeadlessSdk.cs (the editor assembly
// does not see this one); core-tests compare the two copies.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

public static class AIInstallMark
{
    public const string FileName = "install-mark.json";

    // ---- SourcesHash BEGIN (same text in Assets/HeadlessTools/Editor/HeadlessSdk.cs)
    public static string SourcesHash(string scriptsRoot)
    {
        var rel = new List<string>();
        string root = Path.GetFullPath(scriptsRoot).TrimEnd('\\', '/');
        foreach (var f in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories))
            rel.Add(Path.GetFullPath(f).Substring(root.Length + 1).Replace('\\', '/'));
        rel.Sort(StringComparer.Ordinal);
        using (var sha = SHA256.Create())
        {
            foreach (var r in rel)
            {
                byte[] name = Encoding.UTF8.GetBytes(r + "\n");
                sha.TransformBlock(name, 0, name.Length, null, 0);
                byte[] body = File.ReadAllBytes(Path.Combine(root, r));
                sha.TransformBlock(body, 0, body.Length, null, 0);
                sha.TransformBlock(new byte[] { 10 }, 0, 1, null, 0);
            }
            sha.TransformFinalBlock(new byte[0], 0, 0);
            var sb = new StringBuilder();
            for (int i = 0; i < 8; i++) sb.Append(sha.Hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString() + ":" + rel.Count.ToString(CultureInfo.InvariantCulture);
        }
    }
    // ---- SourcesHash END

    public static string Json(string commit, string branch, bool dirty, string time, string sources)
    {
        var sb = new StringBuilder();
        sb.Append("{\"commit\":"); AISceneJson.Str(sb, commit);
        sb.Append(",\"branch\":"); AISceneJson.Str(sb, branch);
        sb.Append(",\"dirty\":").Append(dirty ? "true" : "false");
        sb.Append(",\"time\":"); AISceneJson.Str(sb, time);
        sb.Append(",\"sources\":"); AISceneJson.Str(sb, sources);
        return sb.Append('}').ToString();
    }

    /// <summary>The code text of a marker: "<commit 12>[+dirty]@<branch>".</summary>
    public static string Code(Dictionary<string, object> mark)
    {
        string c = AISceneJson.GetS(mark, "commit");
        if (c.Length > 12) c = c.Substring(0, 12);
        return c + (AISceneJson.GetB(mark, "dirty") ? "+dirty" : "") + "@" + AISceneJson.GetS(mark, "branch");
    }

    /// <summary>The installed code of a mod folder (see the file comment).</summary>
    public static string Check(string modDir)
    {
        string path = Path.Combine(modDir, FileName);
        if (!File.Exists(path)) return "unmarked";
        var mark = AISceneJson.Parse(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
        if (mark == null) return "unmarked";
        string code = Code(mark);
        string root = Path.Combine(modDir, "Scripts", "Scripts");
        if (!Directory.Exists(root)) return "stale:" + code;
        return SourcesHash(root) == AISceneJson.GetS(mark, "sources") ? code : "stale:" + code;
    }
}
