using System.Text;

namespace API;

public static class Utils
{
    //https://learn.microsoft.com/en-us/windows/win32/fileio/naming-a-file
    //less than 32 is control *forbidden*
    //34 is " *forbidden*
    //42 is * *forbidden*
    //47 is / *forbidden*
    //58 is : *forbidden*
    //60 is < *forbidden*
    //62 is > *forbidden*
    //63 is ? *forbidden*
    //92 is \ *forbidden*
    //124 is | *forbidden*
    //127 is delete *forbidden*
    //Below 127 all except *******
    private static readonly int[] ForbiddenCharsBelow127 = [34, 42, 47, 58, 60, 62, 63, 92, 124, 127];
    //Above 127 none except *******
    private static readonly int[] IncludeCharsAbove127 = [128, 138, 142];
    //128 is € include
    //138 is Š include
    //142 is Ž include
    //152 through 255 looks fine except 157, 172, 173, 175 *******
    private static readonly int[] ForbiddenCharsAbove152 = [157, 172, 173, 175];
    public static string CleanNameForWindows(this string name)
    {
        StringBuilder sb = new ();
        foreach (char c in name)
        {
            if (c >= 32 && c < 127 && !ForbiddenCharsBelow127.Contains(c))
                sb.Append(c);
            else if (c > 127 && c < 152 && IncludeCharsAbove127.Contains(c))
                sb.Append(c);
            else if(c >= 152 && c <= 255 && !ForbiddenCharsAbove152.Contains(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Removes brackets a missing value left empty ("Title ()" for a series without a year, "Ch.7 []") and doubled spaces
    /// </summary>
    public static string RemoveEmptyBrackets(this string name)
    {
        string s = System.Text.RegularExpressions.Regex.Replace(name, @"\s*(\(\s*\)|\[\s*\]|\{\s*\})", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @" {2,}", " ");
        return s.Trim();
    }

    /// <summary>
    /// Linux allows at most 255 bytes per file or folder name. Shortens <paramref name="name"/> to
    /// <paramref name="maxBytes"/> (UTF-8) by cutting the end, keeping <paramref name="extension"/>
    /// (e.g. a chapter title that lists 40 character names).
    /// </summary>
    public static string FitFileName(this string name, string extension = "", int maxBytes = 240)
    {
        if (Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(extension) <= maxBytes)
            return name + extension;
        int budget = maxBytes - Encoding.UTF8.GetByteCount(extension);
        StringBuilder sb = new();
        int used = 0;
        foreach (System.Text.Rune rune in name.EnumerateRunes())
        {
            int size = rune.Utf8SequenceLength;
            if (used + size > budget)
                break;
            sb.Append(rune.ToString());
            used += size;
        }
        string cut = sb.ToString().TrimEnd(' ', '-', '_', ',', '.', '(', '[', '{');
        return cut + extension;
    }

    /// <summary>
    /// Builds a URI
    /// </summary>
    public static Uri BuildUri(string basePath, string relativePath) => BuildUri(new Uri(basePath), relativePath);
    
    public static Uri BuildUri(Uri basePath, string relativePath) => new (new Uri(basePath.AbsoluteUri.TrimEnd('/') + '/'), relativePath.TrimStart('/')); //Shenanigans
}