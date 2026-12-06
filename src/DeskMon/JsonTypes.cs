using System.Text.Json.Serialization;

namespace DeskMon;

/// <summary>
/// The JSON shapes DeskMon reads and writes, described at compile time.
/// Without it, System.Text.Json works each type out by reflection the first
/// time it meets it - on the UI thread, during startup, for settings.json -
/// and ReadyToRun can't precompile that. With it, the metadata is ordinary
/// code that is precompiled like the rest.
///
/// No options here: each caller keeps its own (indenting, comments, trailing
/// commas) and only takes its type information from this - see
/// AppSettings.Options and Achievements.Book.Options. Types written with the
/// default options use <see cref="Default"/> as it is, which has the same
/// defaults, so every file comes out exactly as before.
/// </summary>
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(Notes.Achievements.Book))]
[JsonSerializable(typeof(Notes.NotesStore.HeldNote))]
[JsonSerializable(typeof(Notes.SessionHistory.OpenSession))]
internal sealed partial class JsonTypes : JsonSerializerContext
{
}
