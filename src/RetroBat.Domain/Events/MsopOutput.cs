namespace RetroBat.Domain.Events;

/// <summary>MSOP's player-qualified or cabinet-wide output. Preserve vendor names,
/// including future FFB suffixes. A number is a level, not necessarily a pulse.</summary>
public sealed record MsopOutput(int? Player, string Name)
{
    public static MsopOutput? Parse(string? key)
    {
        if (key is null || !key.StartsWith("MSOP_", StringComparison.OrdinalIgnoreCase))
            return null;

        var name = key[5..];
        if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return null;

        if (name.Length > 1 && (name[0] is 'p' or 'P') && char.IsAsciiDigit(name[1]))
        {
            var end = name.IndexOf('_');
            if (end < 2 || end == name.Length - 1 ||
                !int.TryParse(name.AsSpan(1, end - 1), out var player) || player <= 0)
                return null;
            return new(player, name[(end + 1)..]);
        }
        return new(null, name);
    }
}
