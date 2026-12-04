namespace RengaAccessControl;

[Flags]
internal enum Right { None = 0, Edit = 1, Move = 2, Delete = 4, All = Edit | Move | Delete }
internal sealed record Grant(Right Rights, DateTimeOffset Expires);
internal sealed record AccessRequest(Guid ObjectId, string UserSection, Right Rights, DateTimeOffset Created);
internal sealed class Policy
{
    public string UserSection { get; set; } = "АР";
    public Dictionary<Guid, string> Sections { get; } = new();
    public Dictionary<(Guid, string), Grant> Grants { get; } = new();
    public List<AccessRequest> Requests { get; } = new();
    public bool Can(Guid id, Right right, DateTimeOffset now) =>
        Sections.TryGetValue(id, out var s) && s == UserSection ||
        Grants.TryGetValue((id, UserSection), out var g) && g.Expires > now && (g.Rights & right) == right;
    public string Section(Guid id) => Sections.GetValueOrDefault(id, "НЕ НАЗНАЧЕН");
}
