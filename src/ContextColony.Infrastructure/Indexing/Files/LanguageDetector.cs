using ContextColony.Application.Indexing;

namespace ContextColony.Infrastructure.Indexing.Files;

/// <summary>
/// Maps a path to a language id by file name, then extension. Returning null means "do not index"
/// (binary formats, lock files, generated assets). Content-level binary sniffing is done separately
/// by <see cref="LooksBinary"/> because a path alone cannot prove a file is text.
/// </summary>
public sealed class LanguageDetector : ILanguageDetector
{
    private static readonly Dictionary<string, string> FileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Dockerfile"] = "dockerfile", ["Containerfile"] = "dockerfile", ["Makefile"] = "makefile", ["GNUmakefile"] = "makefile",
        ["Jenkinsfile"] = "groovy", ["Vagrantfile"] = "ruby", ["Gemfile"] = "ruby", ["Rakefile"] = "ruby", ["Procfile"] = "text",
        ["go.mod"] = "gomod", ["go.sum"] = "", ["Pipfile"] = "toml", ["Pipfile.lock"] = "", ["Cargo.lock"] = "", ["poetry.lock"] = "",
        ["package-lock.json"] = "", ["yarn.lock"] = "", ["pnpm-lock.yaml"] = "", ["composer.lock"] = "", ["packages.lock.json"] = "", ["Gemfile.lock"] = "",
        [".env.example"] = "dotenv", [".env.sample"] = "dotenv", [".env.template"] = "dotenv", [".env.dist"] = "dotenv", [".env.defaults"] = "dotenv",
        [".editorconfig"] = "ini", [".gitignore"] = "", [".dockerignore"] = "", [".gitattributes"] = "", ["CODEOWNERS"] = "text",
        ["LICENSE"] = "text", ["LICENCE"] = "text", ["NOTICE"] = "text", ["requirements.txt"] = "pip-requirements",
    };

    private static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp", [".csx"] = "csharp", [".fs"] = "fsharp", [".fsx"] = "fsharp", [".vb"] = "vb",
        [".csproj"] = "msbuild", [".fsproj"] = "msbuild", [".vbproj"] = "msbuild", [".props"] = "msbuild", [".targets"] = "msbuild", [".sln"] = "text", [".slnx"] = "xml",
        [".ts"] = "typescript", [".tsx"] = "typescript", [".mts"] = "typescript", [".cts"] = "typescript",
        [".js"] = "javascript", [".jsx"] = "javascript", [".mjs"] = "javascript", [".cjs"] = "javascript",
        [".vue"] = "vue", [".svelte"] = "svelte", [".astro"] = "astro",
        [".py"] = "python", [".pyi"] = "python", [".go"] = "go", [".java"] = "java", [".kt"] = "kotlin", [".kts"] = "kotlin", [".scala"] = "scala", [".groovy"] = "groovy", [".gradle"] = "groovy",
        [".rs"] = "rust", [".rb"] = "ruby", [".php"] = "php", [".swift"] = "swift", [".m"] = "objective-c", [".c"] = "c", [".h"] = "c", [".cpp"] = "cpp", [".cc"] = "cpp", [".hpp"] = "cpp",
        [".dart"] = "dart", [".ex"] = "elixir", [".exs"] = "elixir", [".erl"] = "erlang", [".clj"] = "clojure", [".lua"] = "lua", [".r"] = "r", [".jl"] = "julia",
        [".sh"] = "shell", [".bash"] = "shell", [".zsh"] = "shell", [".ps1"] = "powershell", [".psm1"] = "powershell", [".bat"] = "batch", [".cmd"] = "batch",
        [".sql"] = "sql", [".psql"] = "sql", [".prisma"] = "prisma", [".graphql"] = "graphql", [".gql"] = "graphql", [".proto"] = "protobuf",
        [".json"] = "json", [".jsonc"] = "json", [".yaml"] = "yaml", [".yml"] = "yaml", [".toml"] = "toml", [".xml"] = "xml", [".ini"] = "ini", [".cfg"] = "ini", [".conf"] = "ini",
        [".properties"] = "properties", [".env"] = "dotenv", [".tf"] = "hcl", [".tfvars"] = "hcl", [".hcl"] = "hcl", [".bicep"] = "bicep",
        [".md"] = "markdown", [".mdx"] = "markdown", [".markdown"] = "markdown", [".rst"] = "rst", [".adoc"] = "asciidoc", [".txt"] = "text",
        [".html"] = "html", [".htm"] = "html", [".cshtml"] = "razor", [".razor"] = "razor", [".css"] = "css", [".scss"] = "scss", [".less"] = "less",
        [".dockerfile"] = "dockerfile",
    };

    public string? Detect(string path)
    {
        var file = path[(path.LastIndexOf('/') + 1)..];
        if (FileNames.TryGetValue(file, out var byName)) return byName.Length == 0 ? null : byName;
        if (file.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".Dockerfile", StringComparison.OrdinalIgnoreCase)) return "dockerfile";
        if (file.StartsWith("requirements", StringComparison.OrdinalIgnoreCase) && file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return "pip-requirements";
        if (file.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".map", StringComparison.OrdinalIgnoreCase)) return null;
        if (file.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase) && path.Contains("node_modules", StringComparison.Ordinal)) return null;
        if (file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase)) return null;
        var dot = file.LastIndexOf('.');
        if (dot < 0) return null;
        return Extensions.GetValueOrDefault(file[dot..]);
    }

    /// <summary>Git's heuristic: a NUL byte in the first 8000 bytes means binary.</summary>
    public static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        var n = Math.Min(bytes.Length, 8000);
        return bytes[..n].IndexOf((byte)0) >= 0;
    }
}
