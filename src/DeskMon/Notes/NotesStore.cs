using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DeskMon.Notes;

/// <summary>
/// Per-game notes on disk: one file per game, in app\notes.
///
/// Notes are stored as RTF so bold, italics, alignment and numbered lists
/// survive. RTF is still a text format that WordPad, Word and LibreOffice all
/// open, so the notes outlive this program - which was the point of plain text
/// before formatting was needed.
///
/// Plain .txt files from before the change are still read. Nothing rewrites or
/// deletes them: the first save of a converted note writes the .rtf alongside,
/// and the .txt stays put as a backup.
/// </summary>
public sealed class NotesStore
{
    /// <summary>Used whenever no game is running.</summary>
    public const string GeneralNotes = "General";

    private readonly string _folder;

    public NotesStore(string? folderOverride)
    {
        _folder = string.IsNullOrWhiteSpace(folderOverride)
            ? Path.Combine(DataFolder.Root, "notes")   // the user's own - see DataFolder
            : folderOverride!;

        try
        {
            Directory.CreateDirectory(_folder);
        }
        catch
        {
            // Read-only location; load/save degrade to doing nothing and the
            // window shows the error in its status line.
        }
    }

    public string FolderPath => _folder;

    /// <summary>Where this game's notes are written.</summary>
    public string PathFor(string gameName) => Path.Combine(_folder, SafeFileName(gameName) + ".rtf");

    /// <summary>The pre-formatting plain text file, read only as a fallback.</summary>
    public string LegacyPathFor(string gameName) => Path.Combine(_folder, SafeFileName(gameName) + ".txt");

    /// <summary>
    /// When this game's notes were last written, or null if it has none. Used
    /// so that opening notes says how old they are rather than just "Loaded" -
    /// the point of keeping them is coming back months later.
    /// </summary>
    public DateTime? LastSaved(string gameName)
    {
        try
        {
            var rtf = new FileInfo(PathFor(gameName));
            if (rtf.Exists)
                return rtf.LastWriteTime;

            var legacy = new FileInfo(LegacyPathFor(gameName));
            return legacy.Exists ? legacy.LastWriteTime : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The stored RTF, or null if this game has none yet. Throws when the file
    /// is there but can't be read: it used to come back null as well, which
    /// read as "no notes yet", and the next save or session note then wrote
    /// over the real file - with no backup, as there seemed to be nothing to
    /// keep. Shared for writers, and tried a few times, so a word processor
    /// holding the note open or a passing scan doesn't count as unreadable.
    /// </summary>
    public byte[]? LoadRtf(string gameName)
    {
        string path = PathFor(gameName);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                                                  FileShare.ReadWrite | FileShare.Delete);
                var data = new byte[stream.Length];
                stream.ReadExactly(data);
                return data;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < ReadAttempts)
            {
                System.Threading.Thread.Sleep(100);
            }
        }
    }

    private const int ReadAttempts = 3;

    /// <summary>Plain text from an older .txt file, or null if there isn't one.</summary>
    public string? LoadLegacyText(string gameName)
    {
        try
        {
            string path = LegacyPathFor(gameName);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the notes. Returns null on success, or the reason it failed.
    /// <paramref name="hasContent"/> is false for an empty document, which is
    /// not written unless a file already exists - so merely launching a game
    /// never litters the folder with empty notes.
    /// </summary>
    public string? SaveRtf(string gameName, byte[] data, bool hasContent)
    {
        try
        {
            string path = PathFor(gameName);
            if (!hasContent && !File.Exists(path))
                return null;

            Directory.CreateDirectory(_folder);

            // Atomically, so an autosave interrupted by a crash or a power cut
            // cannot leave the notes truncated - they are meant to outlive this
            // program, and the save runs every 1.5 s while you type.
            AtomicFile.WriteAllBytes(path, data);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>A session note waiting for its game's notes file to be readable - see <see cref="HoldNote"/>.</summary>
    public sealed record HeldNote(string Game, string Heading, string Text)
    {
        /// <summary>Its own file, for <see cref="LetGo"/>. Not stored: it is where it was read from.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string Path { get; init; } = string.Empty;
    }

    /// <summary>A subfolder like the backups, so a held note is never listed as a game.</summary>
    private string HeldFolder => Path.Combine(_folder, "held-notes");

    /// <summary>
    /// Keeps a session note that couldn't go into its notes. Its text exists
    /// nowhere else once the card has closed, and the tray could only say it
    /// was gone. On disk, as the file may stay held past DeskMon's exit. False
    /// if this failed too.
    /// </summary>
    public bool HoldNote(string game, string heading, string text)
    {
        try
        {
            string name = $"{SafeFileName(game)}~{Guid.NewGuid():N}.json";
            AtomicFile.WriteAllText(Path.Combine(HeldFolder, name),
                                    // Precompiled type information, no reflection - see JsonTypes.
                                    System.Text.Json.JsonSerializer.Serialize(new HeldNote(game, heading, text), JsonTypes.Default.HeldNote));
            return true;
        }
        catch (Exception ex)
        {
            App.Log("keeping a session note", ex);
            return false;
        }
    }

    /// <summary>The notes waiting, oldest first, so they go in in the order they were written.</summary>
    public IReadOnlyList<HeldNote> HeldNotes()
    {
        var notes = new List<HeldNote>();
        try
        {
            if (!Directory.Exists(HeldFolder))
                return notes;

            foreach (string file in Directory.EnumerateFiles(HeldFolder, "*.json").OrderBy(File.GetLastWriteTimeUtc))
            {
                // One that can't be read stays on disk and doesn't stop the rest.
                try
                {
                    if (System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(file), JsonTypes.Default.HeldNote) is { } note)
                        notes.Add(note with { Path = file });
                }
                catch (Exception ex)
                {
                    App.Log("reading a kept session note", ex);
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("reading the kept session notes", ex);
        }

        return notes;
    }

    /// <summary>A held note that has gone in. Failing that it would only go in again, so it is logged.</summary>
    public void LetGo(HeldNote note)
    {
        try
        {
            File.Delete(note.Path);
        }
        catch (Exception ex)
        {
            App.Log("clearing a kept session note", ex);
        }
    }

    /// <summary>
    /// Where a full-size screenshot for this game's notes goes:
    /// notes\screenshots\Game\2026-10-17_210412.png. A subfolder per game, so
    /// they can be browsed game by game, and out of the notes folder's own
    /// files, which is what the picker lists. The extension follows the
    /// quality setting - see Screenshot.ExtensionFor.
    /// </summary>
    public string ScreenshotPathFor(string gameName, DateTime takenAt, string extension)
        => Path.Combine(ScreenshotFolderFor(gameName), $"{takenAt:yyyy-MM-dd_HHmmss}{extension}");

    /// <summary>
    /// The one game's screenshots folder - what the pictures window shows, so
    /// one game's pictures are never listed under another's.
    /// </summary>
    public string ScreenshotFolderFor(string gameName)
        => Path.Combine(_folder, "screenshots", SafeFileName(gameName));

    /// <summary>
    /// The screenshot file names every game's saved notes refer to - for the
    /// pictures window, so a picture that was copied into another game's notes
    /// is never taken for unused and deleted from under them. Names, not
    /// paths: they are unique (the time to the second), and a notes folder
    /// that has been moved since would leave every stored path stale.
    ///
    /// Null when some notes couldn't be read, so the answer isn't known. Fewer
    /// names is not the safe way to be wrong, as this once said: a name missing
    /// from here is a picture offered as unused.
    /// </summary>
    public HashSet<string>? ScreenshotNamesInNotes(string? exceptGame)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(_folder))
                return names;   // no notes at all: known, and nothing shows a picture

            string? skip = exceptGame is null ? null : PathFor(exceptGame);

            foreach (string rtf in Directory.EnumerateFiles(_folder, "*.rtf"))
            {
                if (skip is not null && string.Equals(rtf, skip, StringComparison.OrdinalIgnoreCase))
                    continue;

                names.UnionWith(NamesIn(rtf));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return names;
    }

    /// <summary>
    /// The screenshot names in one notes file, read again only when the file
    /// has changed since. The pictures window asks every time it is clicked
    /// into, and notes holding screenshots run to megabytes each: reading
    /// every game's in full each time stalled the window on the way in.
    /// </summary>
    private string[] NamesIn(string rtf)
    {
        DateTime stamp = File.GetLastWriteTimeUtc(rtf);
        lock (_namesCache)
        {
            if (_namesCache.TryGetValue(rtf, out var cached) && cached.Stamp == stamp)
                return cached.Names;
        }

        // Latin-1, a byte per character: RTF is 7-bit text, and the names are
        // plain digits whatever the rest of the file holds. Shared for writers
        // as LoadRtf is: a word processor holding a note open isn't a failure.
        string text;
        using (var stream = new FileStream(rtf, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, System.Text.Encoding.Latin1, detectEncodingFromByteOrderMarks: false))
            text = reader.ReadToEnd();

        string[] names = ScreenshotName.Matches(text).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        lock (_namesCache)
            _namesCache[rtf] = (stamp, names);
        return names;
    }

    private readonly Dictionary<string, (DateTime Stamp, string[] Names)> _namesCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex ScreenshotName =
        new(@"\d{4}-\d{2}-\d{2}_\d{6}\.(?:png|jpg)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Backups kept per game; the oldest go first.</summary>
    private const int BackupsKept = 20;

    /// <summary>
    /// Where the copies made by <see cref="Backup"/> go: notes\backups. A
    /// subfolder, so the picker - which lists only this folder's own files -
    /// never offers a backup as though it were a game.
    /// </summary>
    public string BackupFolder => Path.Combine(_folder, "backups");

    /// <summary>
    /// Copies a game's notes file as it is now into <see cref="BackupFolder"/>,
    /// before the window first writes over it.
    ///
    /// This exists because these notes once disappeared: a bug wrote a blank
    /// document over General.rtf every time DeskMon started, each save looked
    /// like any other, and there was nothing to go back to. A copy taken before
    /// the first overwrite after each load would have held the text.
    ///
    /// Named "Game~2026-10-16_090241.rtf". The tilde is there because it is
    /// rare in game names, so the pruning below - which goes by prefix - can't
    /// mistake "Last Epoch 2" for a backup of "Last Epoch". The newest
    /// <see cref="BackupsKept"/> per game are kept.
    ///
    /// Never throws, and never stops a save: a backup that fails is a lost
    /// safety net, but a save that fails is lost notes.
    /// </summary>
    public void Backup(string gameName)
    {
        try
        {
            string source = PathFor(gameName);
            if (!File.Exists(source))
                return;

            Directory.CreateDirectory(BackupFolder);

            string prefix = SafeFileName(gameName) + "~";

            // A copy is taken after every load, so opening the same notes
            // three times without a change in between made three identical
            // copies - HISTORY filled with repeats, and they pushed older,
            // different copies out of the 20 kept.
            if (SameAsNewest(prefix, File.ReadAllBytes(source)))
                return;

            File.Copy(source, FreeBackupPath(prefix), overwrite: false);
            Prune(prefix);
        }
        catch
        {
            // See above: the save goes ahead regardless.
        }
    }

    /// <summary>
    /// <see cref="Backup"/> from bytes already in memory - the file as the
    /// notes window last read or wrote it - on AtomicFile's writer thread.
    /// Done inline, the first save after a load read the notes file, the
    /// newest copy and its neighbours on the UI thread, megabytes for notes
    /// with screenshots. From memory, so the save that follows straight away
    /// can't overwrite the file before the copy is taken.
    /// </summary>
    public void BackupLater(string gameName, byte[] original)
    {
        AtomicFile.Later(() =>
        {
            if (KeepCopy(gameName, original) is { } error)
                App.Log("backing up notes", error);
        });
    }

    /// <summary>The time a copy's name carries, to the second: "yyyy-MM-dd_HHmmss", 17 characters.</summary>
    private const string BackupStamp = "yyyy-MM-dd_HHmmss";

    /// <summary>
    /// A name for a copy taken now that no copy has yet. Named to the second,
    /// two copies in one second - a failed save kept just as notes were
    /// loaded - came out with the same name, and the second wrote over the
    /// first. "_2", "_3" after the time then: "_" sorts after the ".rtf" of
    /// the first, so name order is still age order, which the pruning and
    /// <see cref="SameAsNewest"/> go by. Invariant, as BackupsOf reads it.
    /// </summary>
    private string FreeBackupPath(string prefix)
    {
        string stamp = DateTime.Now.ToString(BackupStamp, System.Globalization.CultureInfo.InvariantCulture);
        string path = Path.Combine(BackupFolder, $"{prefix}{stamp}.rtf");
        for (int n = 2; File.Exists(path); n++)
            path = Path.Combine(BackupFolder, $"{prefix}{stamp}_{n}.rtf");
        return path;
    }

    /// <summary>
    /// Whether the newest copy of one game already holds exactly these bytes.
    /// Only the newest: an older copy with the same text is a real step back
    /// in the history - notes changed and then changed back - and stays.
    /// The length first, so a copy that differs costs no read at all.
    /// </summary>
    private bool SameAsNewest(string prefix, byte[] data)
    {
        string? newest = Directory.EnumerateFiles(BackupFolder, prefix + "*.rtf")
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .FirstOrDefault();

        return newest is not null
            && new FileInfo(newest).Length == data.Length
            && File.ReadAllBytes(newest).AsSpan().SequenceEqual(data);
    }

    /// <summary>
    /// Deletes each copy that is byte for byte the one before it - the
    /// repeats builds before 1.70.0 made on every load (see Backup). The
    /// oldest of a run stays, since its time is when those notes first
    /// looked like that. Neighbours only, as in <see cref="SameAsNewest"/>:
    /// the same text further apart is a real change and its undo.
    /// The length first, so copies that differ are never read.
    /// </summary>
    private void RemoveRepeats(string prefix)
    {
        string? kept = null;
        foreach (string path in Directory.EnumerateFiles(BackupFolder, prefix + "*.rtf")
                     .OrderBy(path => path, StringComparer.Ordinal).ToList())
        {
            if (kept is not null
                && new FileInfo(kept).Length == new FileInfo(path).Length
                && File.ReadAllBytes(kept).AsSpan().SequenceEqual(File.ReadAllBytes(path)))
            {
                File.Delete(path);
                continue;
            }
            kept = path;
        }
    }

    /// <summary>
    /// Keeps the newest <see cref="BackupsKept"/> copies of one game. The
    /// timestamp sorts the way it reads, so name order is age order.
    /// </summary>
    private void Prune(string prefix)
    {
        // Repeats first, so the ones they free make room under the limit.
        RemoveRepeats(prefix);

        var stale = Directory.EnumerateFiles(BackupFolder, prefix + "*.rtf")
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .Skip(BackupsKept);

        foreach (string old in stale)
            File.Delete(old);
    }

    /// <summary>
    /// Writes notes that couldn't be saved over their file into
    /// <see cref="BackupFolder"/> as an ordinary copy, so the notes window's
    /// HISTORY offers them back. For the moment before other notes replace
    /// them on screen: the save had failed - the file held by an antivirus
    /// or a sync tool, or the disk full - and the switch used to throw the
    /// typing away. Null when kept, else why not.
    /// </summary>
    public string? KeepCopy(string gameName, byte[] data)
    {
        try
        {
            Directory.CreateDirectory(BackupFolder);

            string prefix = SafeFileName(gameName) + "~";

            // Already kept, byte for byte: a second failed switch with the
            // same notes on screen would only add a repeat to HISTORY.
            if (SameAsNewest(prefix, data))
                return null;

            AtomicFile.WriteAllBytes(FreeBackupPath(prefix), data);

            // A prune that fails costs only tidiness; the copy is made.
            try { Prune(prefix); } catch { }
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Deletes every copy of one game - the notes window's Clear history.
    /// The same exact prefix as <see cref="BackupsOf"/>, so it takes only
    /// what that list showed, never "Last Epoch 2"'s with "Last Epoch"'s.
    /// Null when done, else why not; copies already gone count as done.
    /// </summary>
    public string? DeleteBackups(string gameName)
    {
        try
        {
            if (!Directory.Exists(BackupFolder))
                return null;

            string prefix = SafeFileName(gameName) + "~";
            foreach (string path in Directory.EnumerateFiles(BackupFolder, prefix + "*.rtf").ToList())
                File.Delete(path);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>One copy made by <see cref="Backup"/>: where it is, when it was taken, how big.</summary>
    public sealed record BackupCopy(string Path, DateTime Taken, long Bytes);

    /// <summary>
    /// A game's copies in <see cref="BackupFolder"/>, newest first - for the
    /// notes window's history list.
    ///
    /// Matched by the exact prefix up to the tilde, as the pruning is, so
    /// "Last Epoch 2" never lists among "Last Epoch"'s. The time comes from the
    /// name rather than the file: File.Copy carries the original's write time
    /// over, which is when the notes were saved, not when the copy was taken.
    /// </summary>
    public IReadOnlyList<BackupCopy> BackupsOf(string gameName)
    {
        try
        {
            if (!Directory.Exists(BackupFolder))
                return Array.Empty<BackupCopy>();

            string prefix = SafeFileName(gameName) + "~";

            // Here too and not only on a new copy: with repeats no longer
            // made, a game might not get a new copy for a long time, and the
            // old repeats would sit in HISTORY until it did. A repeat that
            // can't go is only a repeat, so it never stops the list.
            try { RemoveRepeats(prefix); } catch { }

            var copies = new List<BackupCopy>();

            foreach (string path in Directory.EnumerateFiles(BackupFolder, prefix + "*.rtf"))
            {
                // Without a "_2" a second copy in the same second carries - see FreeBackupPath.
                string stamp = Path.GetFileNameWithoutExtension(path)[prefix.Length..];
                if (stamp.Length > BackupStamp.Length)
                    stamp = stamp[..BackupStamp.Length];
                var info = new FileInfo(path);
                DateTime taken = DateTime.TryParseExact(stamp, BackupStamp,
                                                        System.Globalization.CultureInfo.InvariantCulture,
                                                        System.Globalization.DateTimeStyles.None, out var parsed)
                    ? parsed
                    : info.LastWriteTime;
                copies.Add(new BackupCopy(path, taken, info.Length));
            }

            // Then by name, for two copies in one second: the "_2" is the newer.
            return copies.OrderByDescending(c => c.Taken)
                         .ThenByDescending(c => c.Path, StringComparer.Ordinal)
                         .ToList();
        }
        catch
        {
            return Array.Empty<BackupCopy>();
        }
    }

    /// <summary>
    /// Puts a backup back as the game's notes. Null when done, else why not.
    ///
    /// The notes it replaces are backed up first, so a restore is itself
    /// undone the same way - picking the newer copy from the list. The chosen
    /// copy is read before that backup is made: making it prunes the oldest,
    /// and the oldest may be the very copy being restored.
    /// </summary>
    public string? Restore(string gameName, string backupPath)
    {
        try
        {
            byte[] data = File.ReadAllBytes(backupPath);
            Backup(gameName);

            Directory.CreateDirectory(_folder);
            AtomicFile.WriteAllBytes(PathFor(gameName), data);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Sends a note's files to the Recycle Bin - for the notes window's delete
    /// button. Null when they are gone, else why not.
    ///
    /// The Recycle Bin rather than for good, like the pictures: notes are the
    /// one thing here that can't be measured again, and one click too many
    /// shouldn't cost them. The .txt from before formatting goes too, even
    /// though nothing else ever touches it - left behind, it would put the note
    /// straight back in the picker and be imported again on the next open.
    /// Backups in <see cref="BackupFolder"/> are left alone: they are the
    /// safety net for exactly this.
    /// </summary>
    public string? Delete(string gameName)
    {
        try
        {
            foreach (string path in new[] { PathFor(gameName), LegacyPathFor(gameName) })
                if (RecycleBin.Send(path) is { } error)
                    return error;

            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Every game that has notes, for the picker. Counts both formats, so a
    /// game that has only ever had a .txt still shows up.
    /// </summary>
    public IReadOnlyList<string> ListGames()
    {
        try
        {
            return Directory.EnumerateFiles(_folder, "*.rtf")
                .Concat(Directory.EnumerateFiles(_folder, "*.txt"))
                .Select(Path.GetFileNameWithoutExtension)
                .Where(name => !string.IsNullOrEmpty(name))
                .Select(name => name!)
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Kept: GetInvalidFileNameChars copies the array per call, which was per character of every name in the list.</summary>
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// Game names become file names, and games are full of characters Windows
    /// won't take - "The Witcher 3: Wild Hunt" has a colon. Keep it readable
    /// rather than encoded, since the point is that you can find the file.
    /// </summary>
    public static string SafeFileName(string gameName)
    {
        if (string.IsNullOrWhiteSpace(gameName))
            return GeneralNotes;

        var cleaned = new string(gameName
            .Select(c => Array.IndexOf(InvalidNameChars, c) >= 0 ? '-' : c)
            .ToArray());

        // Collapse the runs a replacement can leave behind, e.g. "Game - - X".
        while (cleaned.Contains("--"))
            cleaned = cleaned.Replace("--", "-");

        cleaned = cleaned.Trim(' ', '.', '-');
        if (cleaned.Length == 0)
            return GeneralNotes;

        // A game called "Con", "Aux" or "Nul" would give CON.rtf and CON.log,
        // which Windows takes for a device and refuses to create: its notes
        // and sessions went unsaved. An underscore after the device part makes
        // it an ordinary name; what comes after a dot counts for nothing here.
        string stem = cleaned.Split('.')[0].TrimEnd();
        return IsDeviceName(stem) ? cleaned.Insert(stem.Length, "_") : cleaned;
    }

    /// <summary>CON, PRN, AUX, NUL, COM0-9 and LPT0-9, in any case - the names Windows keeps for devices.</summary>
    private static bool IsDeviceName(string name)
    {
        if (name.Length == 3)
            return name.Equals("CON", StringComparison.OrdinalIgnoreCase) || name.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || name.Equals("AUX", StringComparison.OrdinalIgnoreCase) || name.Equals("NUL", StringComparison.OrdinalIgnoreCase);

        return name.Length == 4 && char.IsAsciiDigit(name[3])
               && (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase));
    }
}
