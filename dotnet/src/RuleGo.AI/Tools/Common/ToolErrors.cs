namespace RuleGo.AI.Tools.Common;

/// <summary>Tool error codes and their fixed messages (Go: tool/common/errors.go).</summary>
public static class ErrorCodes
{
    public const string InvalidParams = "INVALID_PARAMS", ParseFailed = "PARSE_FAILED", Timeout = "TIMEOUT", Canceled = "CANCELED", NotImplemented = "NOT_IMPLEMENTED";
    public const string FileNotFound = "FILE_NOT_FOUND", FileExists = "FILE_EXISTS", PermissionDenied = "PERMISSION_DENIED", PathEmpty = "PATH_EMPTY", PathInvalid = "PATH_INVALID";
    public const string PathEscape = "PATH_ESCAPE", PathIsDirectory = "PATH_IS_DIRECTORY", DirCreateFailed = "DIR_CREATE_FAILED", DirNotEmpty = "DIR_NOT_EMPTY";
    public const string ReadFailed = "READ_FAILED", ContentEmpty = "CONTENT_EMPTY", FileTooLarge = "FILE_TOO_LARGE", LineOutOfRange = "LINE_OUT_OF_RANGE", EncodingError = "ENCODING_ERROR";
    public const string WriteFailed = "WRITE_FAILED", ContentRequired = "CONTENT_REQUIRED";
    public const string SearchEmpty = "SEARCH_EMPTY", SearchNotFound = "SEARCH_NOT_FOUND", SearchNotUnique = "SEARCH_NOT_UNIQUE", InsertPosEmpty = "INSERT_POS_EMPTY";
    public const string InsertPosNotFound = "INSERT_POS_NOT_FOUND", DeleteLinesEmpty = "DELETE_LINES_EMPTY", DeleteLinesInvalid = "DELETE_LINES_INVALID";
    public const string RegexInvalid = "REGEX_INVALID", RegexTooLong = "REGEX_TOO_LONG", BackupNotFound = "BACKUP_NOT_FOUND", BackupFailed = "BACKUP_FAILED";
    public const string RestoreFailed = "RESTORE_FAILED", VersionInvalid = "VERSION_INVALID", QueryEmpty = "QUERY_EMPTY", PatternInvalid = "PATTERN_INVALID";
    public const string SearchFailed = "SEARCH_FAILED", OperationNotSupported = "OPERATION_NOT_SUPPORTED";

    public static readonly IReadOnlyDictionary<string, string> Messages = new Dictionary<string, string>
    {
        [InvalidParams] = "Invalid parameters", [ParseFailed] = "Failed to parse parameters", [Timeout] = "Operation timeout",
        [Canceled] = "Operation canceled", [NotImplemented] = "Feature not implemented", [FileNotFound] = "File not found",
        [FileExists] = "File already exists", [PermissionDenied] = "Permission denied", [PathEmpty] = "File path cannot be empty",
        [PathInvalid] = "Invalid file path", [PathEscape] = "Path escapes allowed directory", [PathIsDirectory] = "Path is a directory, not a file",
        [DirCreateFailed] = "Failed to create directory", [DirNotEmpty] = "Directory is not empty", [ReadFailed] = "Failed to read file",
        [ContentEmpty] = "Content cannot be empty", [FileTooLarge] = "File size exceeds limit", [LineOutOfRange] = "Line number out of range",
        [EncodingError] = "File encoding error", [WriteFailed] = "Failed to write file", [ContentRequired] = "Content is required",
        [SearchEmpty] = "Search content cannot be empty", [SearchNotFound] = "No matches found",
        [SearchNotUnique] = "Multiple matches found; provide longer context to uniquely locate or use global replace",
        [InsertPosEmpty] = "Must specify insert_after or insert_before", [InsertPosNotFound] = "Insert position not found",
        [DeleteLinesEmpty] = "Delete line numbers cannot be empty", [DeleteLinesInvalid] = "No valid line numbers to delete",
        [RegexInvalid] = "Invalid regex pattern", [RegexTooLong] = "Regex pattern too long (max 1000 chars)", [BackupNotFound] = "Backup not found",
        [BackupFailed] = "Failed to create backup", [RestoreFailed] = "Failed to restore backup", [VersionInvalid] = "Invalid version number",
        [QueryEmpty] = "Search query cannot be empty", [PatternInvalid] = "Invalid file pattern", [SearchFailed] = "Search failed",
        [OperationNotSupported] = "Operation not supported",
    };
}

/// <summary>A tool failure the model should read; its text is "Error: message - detail".</summary>
public sealed class ToolError(string code, string detail) : RuleGoException(Format(code, detail))
{
    public string Code { get; } = code;
    public string Detail { get; } = detail;
    public string Text => Message;

    private static string Format(string code, string detail)
    {
        var msg = ErrorCodes.Messages.GetValueOrDefault(code, "Unknown error");
        return detail.Length > 0 ? $"Error: {msg} - {detail}" : $"Error: {msg}";
    }

    public static bool IsCode(Exception? e, string code) => e is ToolError t && t.Code == code;

    public static ToolError InvalidParams(string d) => new(ErrorCodes.InvalidParams, d);
    public static ToolError ParseFailed(string d) => new(ErrorCodes.ParseFailed, d);
    public static ToolError Timeout(string d) => new(ErrorCodes.Timeout, d);
    public static ToolError PathEmpty() => new(ErrorCodes.PathEmpty, "");
    public static ToolError PathInvalid(string p) => new(ErrorCodes.PathInvalid, p);
    public static ToolError PathEscape(string p) => new(ErrorCodes.PathEscape, p);
    public static ToolError PathIsDirectory(string p) => new(ErrorCodes.PathIsDirectory, $"{p} is a directory, not a file. Specify a file path instead");
    public static ToolError FileNotFound(string p) => new(ErrorCodes.FileNotFound, p);
    public static ToolError FileExists(string p) => new(ErrorCodes.FileExists, $"{p} (use overwrite or append mode)");
    public static ToolError PermissionDenied(string p) => new(ErrorCodes.PermissionDenied, p);
    public static ToolError DirCreateFailed(string p) => new(ErrorCodes.DirCreateFailed, p);
    public static ToolError ContentEmpty() => new(ErrorCodes.ContentEmpty, "");
    public static ToolError ContentRequired() => new(ErrorCodes.ContentRequired, "");
    public static ToolError FileTooLarge(long size, long limit) => new(ErrorCodes.FileTooLarge, $"{size} bytes (limit: {limit})");
    public static ToolError LineOutOfRange(int line, int total) => new(ErrorCodes.LineOutOfRange,
        $"line {line} exceeds file length ({total} lines); re-read the file to verify current content/line count (the file may have changed since you last read it), or use the search operation to locate by content instead of by line number");
    public static ToolError LineNumberInvalid() => new(ErrorCodes.LineOutOfRange, "line number must be >= 1");
    public static ToolError SearchEmpty() => new(ErrorCodes.SearchEmpty, "");
    public static ToolError SearchNotFound(string s) => new(ErrorCodes.SearchNotFound, s);
    public static ToolError SearchNotUnique(int n) => new(ErrorCodes.SearchNotUnique, $"found {n} matches; provide a longer search string to uniquely locate, or set global=true to replace all");
    public static ToolError InsertPosEmpty() => new(ErrorCodes.InsertPosEmpty, "");
    public static ToolError InsertPosNotFound() => new(ErrorCodes.InsertPosNotFound, "");
    public static ToolError DeleteLinesEmpty() => new(ErrorCodes.DeleteLinesEmpty, "");
    public static ToolError DeleteLinesInvalid() => new(ErrorCodes.DeleteLinesInvalid, "");
    public static ToolError RegexInvalid(string d) => new(ErrorCodes.RegexInvalid, d);
    public static ToolError RegexTooLong() => new(ErrorCodes.RegexTooLong, "");
    public static ToolError BackupFailed(string p) => new(ErrorCodes.BackupFailed, p);
    public static ToolError BackupNotFound(string p) => new(ErrorCodes.BackupNotFound, p);
    public static ToolError RestoreFailed(string d) => new(ErrorCodes.RestoreFailed, d);
    public static ToolError VersionInvalid() => new(ErrorCodes.VersionInvalid, "version must be > 0");
    public static ToolError QueryEmpty() => new(ErrorCodes.QueryEmpty, "");
    public static ToolError OperationNotSupported(string op) => new(ErrorCodes.OperationNotSupported, op);
}

/// <summary>Result strings in the Go tools' "Success: ..." form.</summary>
public static class ToolResults
{
    public static string Success(string message) => "Success: " + message;

    public static string SuccessWithData(string message, Dict data) =>
        data.GetValueOrDefault("path") is string p ? $"Success: {message} ({p})" : $"Success: {message}";

    /// <summary>Go json.MarshalIndent with two spaces.</summary>
    public static string Indent(object? data) => GoJson.Serialize(data, indent: true);
}
