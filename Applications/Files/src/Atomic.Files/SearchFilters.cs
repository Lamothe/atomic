namespace Atomic.Files;

internal enum SearchFileType
{
    Any, Audio, Documents, Folders, Images, Pdf, Spreadsheets, Text, Videos, Archives, Presentations, Custom
}

internal readonly record struct SearchFilters(
    SearchFileType Type = SearchFileType.Any,
    DateOnly? From = null,
    DateOnly? Through = null,
    bool FilenamesOnly = false,
    string? MimeType = null)
{
    public bool HasRestrictions => Type != SearchFileType.Any || From.HasValue || Through.HasValue;

    public bool Matches(Gio.FileInfo file, bool acceptUnknownType = false)
    {
        if ((From.HasValue || Through.HasValue) &&
            (FileSystem.GetModifiedTime(file) is not { } modified || !IncludesDate(DateOnly.FromDateTime(modified))))
            return false;

        if (Type == SearchFileType.Any)
            return true;
        if (FileSystem.IsDirectory(file))
            return Type == SearchFileType.Folders || Type == SearchFileType.Custom && MatchesMime("inode/directory");

        var mime = file.GetContentType() ?? file.GetAttributeString("standard::fast-content-type") ?? "";
        if (acceptUnknownType && mime is "" or "application/octet-stream")
            return Type != SearchFileType.Folders;
        return Type switch
        {
            SearchFileType.Audio => mime.StartsWith("audio/", StringComparison.Ordinal),
            SearchFileType.Images => mime.StartsWith("image/", StringComparison.Ordinal),
            SearchFileType.Videos => mime.StartsWith("video/", StringComparison.Ordinal),
            SearchFileType.Text => mime.StartsWith("text/", StringComparison.Ordinal),
            SearchFileType.Pdf => mime == "application/pdf",
            SearchFileType.Documents => IsDocument(mime),
            SearchFileType.Spreadsheets => IsSpreadsheet(mime),
            SearchFileType.Presentations => IsPresentation(mime),
            SearchFileType.Archives => mime is "application/zip" or "application/x-tar" or "application/gzip" or
                "application/x-bzip2" or "application/x-xz" or "application/x-7z-compressed" or
                "application/vnd.rar" or "application/x-rar" or "application/zstd",
            SearchFileType.Custom => MatchesMime(mime),
            _ => false
        };
    }

    private bool MatchesMime(string mime) => MimeType is { } pattern && (pattern.EndsWith("/*", StringComparison.Ordinal)
        ? mime.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
        : mime.Equals(pattern, StringComparison.OrdinalIgnoreCase));

    private bool IncludesDate(DateOnly day) => (!From.HasValue || day >= From) && (!Through.HasValue || day <= Through);

    private static bool IsDocument(string mime) => mime.StartsWith("text/", StringComparison.Ordinal) ||
        mime is "application/pdf" or "application/rtf" or "application/msword" or "application/epub+zip" ||
        mime.StartsWith("application/vnd.oasis.opendocument.", StringComparison.Ordinal) ||
        mime.StartsWith("application/vnd.openxmlformats-officedocument.", StringComparison.Ordinal) ||
        mime.StartsWith("application/vnd.ms-word", StringComparison.Ordinal) || IsSpreadsheet(mime) || IsPresentation(mime);

    private static bool IsSpreadsheet(string mime) => mime is "text/csv" or "text/tab-separated-values" ||
        mime.Contains("spreadsheet", StringComparison.Ordinal) || mime.StartsWith("application/vnd.ms-excel", StringComparison.Ordinal);

    private static bool IsPresentation(string mime) => mime.Contains("presentation", StringComparison.Ordinal) ||
        mime.StartsWith("application/vnd.ms-powerpoint", StringComparison.Ordinal);
}
