namespace RengaAccessControl;

public sealed class RacConfig
{
    public string PolicyRoot { get; set; } = "";
    public string[] AdministratorSids { get; set; } = Array.Empty<string>();
}
public sealed class RacRule
{
    public string Section { get; set; } = "";
    public string AuthorSid { get; set; } = "";
    public string AuthorName { get; set; } = "";
    public DateTimeOffset? CreatedUtc { get; set; }
}
public sealed class RacGrant
{
    public Guid ObjectId { get; set; }
    public string Sid { get; set; } = "";
    public int Rights { get; set; }
    public DateTimeOffset ExpiresUtc { get; set; }
}
public sealed class RacRequest
{
    public Guid RequestId { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid ModelId { get; set; }
    public Guid ObjectId { get; set; }
    public string Sid { get; set; } = "";
    public string User { get; set; } = "";
    public int Rights { get; set; }
    public string Reason { get; set; } = "";
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public bool Valid() => RequestId!=Guid.Empty && ObjectId!=Guid.Empty && Rights>0 && (Rights & ~7)==0 && !string.IsNullOrWhiteSpace(Sid);
}
public sealed class RacPolicyFile
{
    public int Schema { get; set; } = 1;
    public Guid ProjectId { get; set; }
    public Guid ModelId { get; set; }
    public long Revision { get; set; }
    public Dictionary<string,string> Users { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<Guid,RacRule> Objects { get; set; } = new();
    public List<RacGrant> Grants { get; set; } = new();
    public HashSet<Guid> Reviewed { get; set; } = new();
    public bool Can(string sid,Guid obj,int rights,DateTimeOffset now)
    {
        if(rights<=0||(rights&~7)!=0||!Users.TryGetValue(sid,out var section)||string.IsNullOrWhiteSpace(section)||!Objects.TryGetValue(obj,out var rule))return false;
        if(string.Equals(section,rule.Section,StringComparison.OrdinalIgnoreCase))return true;
        int combined=0;foreach(var g in Grants)if(g.ObjectId==obj&&g.Sid==sid&&g.ExpiresUtc>now)combined|=g.Rights;
        return (combined&rights)==rights;
    }
}

