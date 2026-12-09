using System.Text.Json.Nodes;

namespace IdePlusPlus.Copilot.Core;

/// <summary>
/// Read-only tools that let the model actually investigate the open solution on demand.
///
/// Before these existed, the only callable tools were propose_edit/propose_plan plus whatever MCP
/// servers the user had configured - file context reached the model exclusively as pre-injected
/// system messages (the open file, and top-K embedding search hits). That gap made Plan Mode's
/// "investigate first" instruction impossible to satisfy: a capable model would obediently reach
/// for the only exploration-shaped tools it had (e.g. Playwright browser automation) and loop until
/// the tool-iteration cap. These tools close that gap.
/// </summary>
public static class WorkspaceTools
{
    public const string ReadFileToolName = "read_file";
    public const string ListFilesToolName = "list_files";
    public const string SearchCodebaseToolName = "search_codebase";
    public const string SearchTextToolName = "search_text";
    public const string FindFilesToolName = "find_files";

    public static bool IsWorkspaceTool(string toolName) =>
        toolName is ReadFileToolName or ListFilesToolName or SearchCodebaseToolName
            or SearchTextToolName or FindFilesToolName;

    public static readonly ToolDefinition ReadFile = new(
        Name: ReadFileToolName,
        Description: "Read a file from the open solution. Use this to inspect real code before answering or planning - " +
                     "never guess at a file's contents. Each line is returned prefixed with its 1-based line number " +
                     "followed by ': '. Those prefixes are NOT part of the file - use them for propose_edit's " +
                     "start_line/end_line, and never copy them into propose_edit's new_text. A file you have already " +
                     "read this conversation does not need re-reading unless you have since changed it - but "
                     + "if you have changed it, do re-read, because the line numbers below your edit have moved. "
                     + "Long files come back a page at a time; the reply says how to read the rest.",
        ParametersSchema: JsonNode.Parse("""
            {
              "type": "object",
              "properties": {
                "file": { "type": "string", "description": "Path relative to the solution directory, e.g. src/Foo/Bar.cs" },
                "offset": { "type": "integer", "description": "1-based line to start from. Use this to continue reading a file whose reply said it was truncated. Omit to start at the beginning." },
                "limit": { "type": "integer", "description": "Maximum number of lines to return. Omit to get as many as fit." }
              },
              "required": ["file"]
            }
            """)!);

    public static readonly ToolDefinition ListFiles = new(
        Name: ListFilesToolName,
        Description: "List files and folders in the open solution, to discover what exists before reading specific files. " +
                     "Build output (bin/obj), .git and .vs are excluded.",
        ParametersSchema: JsonNode.Parse("""
            {
              "type": "object",
              "properties": {
                "directory": { "type": "string", "description": "Optional path relative to the solution directory. Omit for the solution root." },
                "recursive": { "type": "boolean", "description": "List nested contents too. Defaults to false." }
              }
            }
            """)!);

    public static readonly ToolDefinition SearchCodebase = new(
        Name: SearchCodebaseToolName,
        Description: "Semantic search over the indexed codebase, returning the most relevant code chunks. " +
                     "Use when you don't yet know which file to read. Requires the codebase to have been indexed.",
        ParametersSchema: JsonNode.Parse("""
            {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "What to search for, in natural language." }
              },
              "required": ["query"]
            }
            """)!);

    /// <summary>
    /// Exact text search. search_codebase is a similarity search and needs an index; find_references
    /// needs the C# model loaded and knows nothing of XAML, JSON, csproj or markdown. Without this the
    /// only way to answer "where else does this string appear" was run_command, which is opt-in and
    /// asks the user to confirm every call - so in practice the model guessed instead.
    /// </summary>
    public static readonly ToolDefinition SearchText = new(
        Name: SearchTextToolName,
        Description: "Search the open solution's files for exact text or a regular expression, like grep. Returns " +
                     "each matching line as path:line: text. Use it for anything search_codebase (a similarity " +
                     "search) or find_references (C# only, needs the code model loaded) cannot answer: string " +
                     "literals, config keys, XAML bindings, resource names, TODOs, or every use of a name across " +
                     "file types. Files open in the editor are searched as they stand, unsaved changes included. " +
                     "bin, obj, .git, .vs and node_modules are skipped, as are binary files.",
        ParametersSchema: JsonNode.Parse("""
            {
              "type": "object",
              "properties": {
                "pattern": { "type": "string", "description": "The text to find. Plain text unless 'regex' is true." },
                "regex": { "type": "boolean", "description": "Treat pattern as a .NET regular expression. Defaults to false." },
                "caseSensitive": { "type": "boolean", "description": "Match case exactly. Defaults to false." },
                "include": { "type": "string", "description": "Optional glob(s) limiting which files are searched, comma-separated, e.g. '*.cs' or '*.xaml,*.xaml.cs' or 'src/**/*.json'. A glob without '/' matches the file name; one with '/' matches the path relative to the solution." },
                "directory": { "type": "string", "description": "Optional folder to search under, relative to the solution directory. Omit for the whole solution." },
                "maxResults": { "type": "integer", "description": "Most matching lines to return. Defaults to 100, at most 300." }
              },
              "required": ["pattern"]
            }
            """)!);

    public static readonly ToolDefinition FindFiles = new(
        Name: FindFilesToolName,
        Description: "Find files in the open solution by name or path glob, e.g. '*Tests.csproj', 'appsettings*.json' " +
                     "or 'src/**/Views/*.xaml'. Faster and more complete than a recursive list_files when you know " +
                     "roughly what a file is called. bin, obj, .git, .vs and node_modules are skipped.",
        ParametersSchema: JsonNode.Parse("""
            {
              "type": "object",
              "properties": {
                "pattern": { "type": "string", "description": "Glob(s), comma-separated. '*' and '?' stay within one folder, '**' spans folders. A glob without '/' matches the file name; one with '/' matches the path relative to the solution." },
                "directory": { "type": "string", "description": "Optional folder to search under, relative to the solution directory. Omit for the whole solution." }
              },
              "required": ["pattern"]
            }
            """)!);

    public static IReadOnlyList<ToolDefinition> All => [ReadFile, ListFiles, SearchCodebase, SearchText, FindFiles];
}
