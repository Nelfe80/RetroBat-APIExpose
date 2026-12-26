namespace RetroBat.Domain.Events;

/// <summary>U-Shoot network OutputId. Only enabled on explicitly configured feeds.</summary>
public sealed record UShootOutput(int? Player, string Name)
{
    public static UShootOutput Parse(string key) =>
        key.Length > 3 && key[0] == 'P' && key[1] is >= '1' and <= '9' && key[2] == '_'
            ? new(key[1]-'0',key[3..]) : new(null,key);
}
