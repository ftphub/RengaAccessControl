using RengaAccessControl;
using System.Text.Json;
var p=new RacPolicyFile{ProjectId=Guid.NewGuid(),ModelId=Guid.NewGuid()};var a=Guid.NewGuid();var b=Guid.NewGuid();var now=DateTimeOffset.UtcNow;var failed=0;
void Test(string n,bool ok){Console.WriteLine((ok?"PASS ":"FAIL ")+n);if(!ok)failed++;}
p.Users["SID-A"]="АР";p.Users["SID-B"]="ВК";p.Objects[a]=new RacRule{Section="АР"};p.Objects[b]=new RacRule{Section="ВК"};
Test("same section",p.Can("SID-A",a,7,now));Test("different section",!p.Can("SID-A",b,4,now));Test("unknown object and user",!p.Can("SID-A",Guid.NewGuid(),4,now)&&!p.Can("unknown",a,4,now));Test("invalid masks",!p.Can("SID-A",a,0,now)&&!p.Can("SID-A",a,8,now));
p.Grants.Add(new(){Sid="SID-A",ObjectId=b,Rights=2,ExpiresUtc=now.AddMinutes(1)});Test("move only",p.Can("SID-A",b,2,now)&&!p.Can("SID-A",b,4,now));p.Grants.Add(new(){Sid="SID-A",ObjectId=b,Rights=4,ExpiresUtc=now.AddMinutes(1)});Test("union",p.Can("SID-A",b,6,now)&&!p.Can("SID-A",b,1,now));Test("exact expiry",!p.Can("SID-A",b,4,now.AddMinutes(1)));Test("different user",!p.Can("unknown",b,4,now));var q=JsonSerializer.Deserialize<RacPolicyFile>(JsonSerializer.Serialize(p))!;Test("round trip",q.ProjectId==p.ProjectId&&q.ModelId==p.ModelId&&q.Can("SID-A",b,6,now));p.Grants.Clear();Test("revoke",!p.Can("SID-A",b,2,now));p.Users.Remove("SID-A");Test("remove user",!p.Can("SID-A",a,7,now));return failed==0?0:1;
