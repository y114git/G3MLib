namespace G3MLib.DataFile;

/// <summary>
/// Plain-language messages for files that cannot be read as a GameMaker data file, so a user sees what the file is and what to pick instead.
/// </summary>
public static class DataFileErrors
{
    private const string PickHint = "Pick the game's data.win (or game.unx, game.ios, data.droid).";

    /// <summary>
    /// The FORM chunk claims more bytes than the file holds.
    /// </summary>
    public const string Truncated = "The data file is cut short, so it is damaged or was not copied in full. Verify the game files (or copy the file again) and retry.";

    /// <summary>
    /// Describes a file whose first bytes are not a FORM chunk header.
    /// </summary>
    /// <param name="head">Up to the first 8 bytes of the file.</param>
    public static string NotADataFile(ReadOnlySpan<byte> head)
    {
        if (head.Length < 8)
            return "The file is empty or too short to be a GameMaker data file. Verify the game files and retry. " + PickHint;
        if (head.StartsWith("PK"u8))
            return "This is a zip archive or a .g3mpatch, not a GameMaker data file. " + PickHint;
        if (head.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF]) || head.StartsWith("Rar!"u8))
            return "This is an archive, not a GameMaker data file. Extract it first. " + PickHint;
        if (head.StartsWith((ReadOnlySpan<byte>)[0xD6, 0xC3, 0xC4]))
            return "This is an xdelta patch, not a GameMaker data file. Apply it to the original data file instead of opening it. " + PickHint;
        if (head.StartsWith("MZ"u8) || head.StartsWith("\u007FELF"u8) || head.StartsWith((ReadOnlySpan<byte>)[0xCF, 0xFA, 0xED, 0xFE])
            || head.StartsWith((ReadOnlySpan<byte>)[0xCE, 0xFA, 0xED, 0xFE]) || head.StartsWith((ReadOnlySpan<byte>)[0xCA, 0xFE, 0xBA, 0xBE]))
            return "This is a program, not a GameMaker data file. If the game folder has no data file next to it, the data is packed inside the program and cannot be opened. " + PickHint;
        return "This is not a GameMaker data file (it does not start with a FORM chunk). It may be from another engine, encrypted or damaged. " + PickHint;
    }
}
