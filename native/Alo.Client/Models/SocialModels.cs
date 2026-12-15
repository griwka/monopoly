// The compact social API responses omit dates and other full-history fields.
namespace Alo.Client.Models;
public sealed record SearchHit(MessageKey Key, string Channel, string Who, string Body);
public sealed record ContextLine(MessageKey Key, string Who, string Body);
public sealed record MemberSummary(string Id, string Name, string? Avatar, string? Frame,
    string? Bio, string? Status, bool? Friend, bool? Online);
