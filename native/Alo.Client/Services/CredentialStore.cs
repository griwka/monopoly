// No credential values in exception messages / ToString / logging.
namespace Alo.Client.Services;

internal interface ITokenSlot
{
    string? Read(); // null ONLY for missing; other failures propagate
    void Add(string token); // caller has verified slot empty
    void Remove(string expected);
}

internal enum SlotResult { Done, Conflict, Unavailable }
internal sealed class CredentialStore(ITokenSlot slot)
{
    internal string? Read() => slot.Read();

    internal SlotResult SaveNew(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return SlotResult.Unavailable;
        try
        {
            var existing = slot.Read();
            if (existing is not null)
                return existing == token ? SlotResult.Done : SlotResult.Conflict;
            try { slot.Add(token); }
            catch (Exception) { /* Add may have committed; check readback below. */ }
            var actual = slot.Read();
            return actual == token ? SlotResult.Done : actual is null ? SlotResult.Unavailable : SlotResult.Conflict;
        }
        catch (Exception) { return SlotResult.Unavailable; }
    }

    internal SlotResult RemoveExpected(string expected)
    {
        if (string.IsNullOrWhiteSpace(expected)) return SlotResult.Unavailable;
        try
        {
            var actual = slot.Read();
            if (actual is null) return SlotResult.Done;
            if (actual != expected) return SlotResult.Conflict;
            try { slot.Remove(expected); }
            catch (Exception) { /* Verify actual result rather than guessing. */ }
            actual = slot.Read();
            return actual is null ? SlotResult.Done : actual == expected ? SlotResult.Unavailable : SlotResult.Conflict;
        }
        catch (Exception) { return SlotResult.Unavailable; }
    }
}

internal sealed class MemoryTokenSlot : ITokenSlot
{
    private string? value;
    public string? Read() => value;
    public void Add(string token) { if (value is not null) throw new InvalidOperationException("Slot occupied"); value = token; }
    public void Remove(string expected) { if (value == expected) value = null; }
}
