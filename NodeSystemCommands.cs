using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace MuseDesktop;

/// <summary>
/// Windows stand-in for Finder tags (files.get_tags / files.update_tags): tag names stored as JSON in
/// the NTFS alternate data stream <c>:Muse.Tags</c> of a file or folder. The stream moves and copies
/// with the item on NTFS, is invisible in Explorer, and saving it keeps the item's modified time.
/// </summary>
public static class FileTags
{
    public const string StreamName = "Muse.Tags";
    public const int MaxTags = 64;
    public const int MaxTagLength = 128;

    public static IReadOnlyList<string> Read(string path)
    {
        EnsureItemExists(path);
        try
        {
            using var fs = new FileStream(path + ":" + StreamName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
            {
                return tags.EnumerateArray()
                    .Where(t => t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                    .Select(t => t.GetString()!)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
            }
            return Array.Empty<string>();
        }
        catch (FileNotFoundException)
        {
            return Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>(); // a damaged stream reads as untagged and is replaced on the next save
        }
    }

    /// <summary>True when the item carries <paramref name="tag"/> (case-insensitive, as tag search on Mac).</summary>
    public static bool HasTag(string path, string tag)
    {
        try
        {
            return Read(path).Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Adds and removes tags (case-sensitive names) and returns the tags read back after saving.</summary>
    public static IReadOnlyList<string> Update(string path, IReadOnlyList<string> add, IReadOnlyList<string> remove)
    {
        EnsureItemExists(path);
        if (add.Count == 0 && remove.Count == 0)
        {
            throw new NodeCommandException("invalid_params", "Pass add, remove or both.");
        }
        foreach (var name in add.Concat(remove)) ValidateName(name);
        var both = add.Intersect(remove, StringComparer.Ordinal).ToList();
        if (both.Count > 0)
        {
            throw new NodeCommandException("invalid_params",
                $"A tag may not appear in both add and remove: {string.Join(", ", both)}.");
        }

        var tags = Read(path).ToList();
        tags.RemoveAll(t => remove.Contains(t, StringComparer.Ordinal));
        foreach (var name in add)
        {
            if (!tags.Contains(name, StringComparer.Ordinal)) tags.Add(name);
        }
        if (tags.Count > MaxTags)
        {
            throw new NodeCommandException("invalid_params", $"An item can carry at most {MaxTags} tags.");
        }

        bool isDirectory = Directory.Exists(path);
        DateTime modified = isDirectory ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path);
        string stream = path + ":" + StreamName;
        try
        {
            if (tags.Count == 0)
            {
                File.Delete(stream);
            }
            else
            {
                File.WriteAllText(stream, JsonSerializer.Serialize(new { tags }), new UTF8Encoding(false));
            }
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            throw new NodeCommandException("tags_unsupported",
                $"Tags could not be saved on {path}: {ex.Message} (tags need an NTFS or ReFS volume).");
        }
        finally
        {
            try
            {
                if (isDirectory) Directory.SetLastWriteTimeUtc(path, modified);
                else File.SetLastWriteTimeUtc(path, modified);
            }
            catch { }
        }
        return Read(path);
    }

    public static IReadOnlyList<string> ReadNameList(JsonElement args, string property)
    {
        if (!args.TryGetProperty(property, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return Array.Empty<string>();
        }
        if (value.ValueKind == JsonValueKind.String) return new[] { value.GetString()! };
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String))
        {
            throw new NodeCommandException("invalid_params", $"{property} must be an array of tag names.");
        }
        return value.EnumerateArray().Select(v => v.GetString()!).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxTagLength || name.Any(char.IsControl) || name != name.Trim())
        {
            throw new NodeCommandException("invalid_params",
                $"Invalid tag name \"{name}\": use 1–{MaxTagLength} visible characters without leading or trailing spaces.");
        }
    }

    private static void EnsureItemExists(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException("Not found: " + path);
    }
}

/// <summary>system.privilege: read-only report of the process elevation and the user's ability to elevate.</summary>
public static class WindowsPrivilege
{
    private const int TokenElevationType = 18;
    private const int TokenElevation = 20;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out int tokenInformation,
        int tokenInformationLength, out int returnLength);

    public static object Describe()
    {
        using var identity = WindowsIdentity.GetCurrent();
        int elevationType = Query(identity.Token, TokenElevationType); // 1 default, 2 full, 3 limited
        bool elevated = Query(identity.Token, TokenElevation) != 0;
        bool administratorRole = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        return new
        {
            user = identity.Name,
            elevated,
            elevation_type = elevationType switch { 2 => "full", 3 => "limited", 1 => "default", _ => "unknown" },
            administrator = administratorRole || elevationType is 2 or 3,
            uac_enabled = ReadUacEnabled(),
            note = "Muse never elevates commands itself. When a task needs administrator rights, ask the user " +
                   "to run it from an elevated terminal or approve the UAC prompt themselves.",
        };
    }

    private static int Query(IntPtr token, int infoClass) =>
        GetTokenInformation(token, infoClass, out int value, sizeof(int), out _) ? value : -1;

    private static bool? ReadUacEnabled()
    {
        try
        {
            object? value = Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", null);
            return value is int i ? i != 0 : null;
        }
        catch
        {
            return null;
        }
    }
}
