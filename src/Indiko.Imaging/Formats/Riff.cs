namespace Indiko.Imaging.Formats;

/// <summary>RIFF helpers.</summary>
internal static class Riff
{
    /// <summary>A four-character code as read big-endian.</summary>
    public static uint Id(string fourCc) =>
        ((uint)fourCc[0] << 24) | ((uint)fourCc[1] << 16) | ((uint)fourCc[2] << 8) | fourCc[3];
}
