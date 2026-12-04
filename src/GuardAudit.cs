using System.Globalization;
using IModel = Renga.IModel;

namespace RengaAccessControl;

public sealed partial class Plugin
{
    // Limited read-only observation, not a reconstruction snapshot or a complete model hash.
    // Pinned is a protection-control parameter, not a business/geometry edit.
    // Official Renga API Parameters: 35da2547-cd4b-4245-bd9c-a0538c402bb8.
    // It remains monitored independently by ReconcileGuard and Snapshot.
    private static readonly Guid AuditPinnedParameter = new("35da2547-cd4b-4245-bd9c-a0538c402bb8");
    private sealed record AuditState(string Placement, Dictionary<Guid,string> Parameters, bool PinParameterPresent);
    private static AuditState ReadColumnAudit(Renga.IModelObject obj)
    {
        var level=obj as Renga.ILevelObject ?? throw new InvalidOperationException("ILevelObject unavailable");
        var pl=level.GetPlacement(); var o=pl.Origin; var x=pl.AxisX; var z=pl.AxisZ;
        string placement=FormattableString.Invariant($"level={level.LevelId}; origin={o.X:F6},{o.Y:F6},{o.Z:F6}; x={x.X:F8},{x.Y:F8},{x.Z:F8}; z={z.X:F8},{z.Y:F8},{z.Z:F8}; offset={level.VerticalOffset:F6}");
        var pars=obj.GetParameters() ?? throw new InvalidOperationException("Parameters unavailable");
        var ids=pars.GetIds(); var result=new Dictionary<Guid,string>(); bool pinParameterPresent=false;
        for(int i=0;i<ids.Count;i++)
        {
            Guid id=ids.Get(i);
            if(id==AuditPinnedParameter){pinParameterPresent=true;continue;}
            var p=pars.Get(id);
            if(p.IsReadOnly)continue;
            if(!p.HasValue){result[id]="<unset>";continue;}
            // Value type numbers match the public Renga API enum; unsupported types are omitted.
            string? v=(int)p.ValueType switch
            {
                1 => "bool:"+p.GetBoolValue(),
                2 => "int:"+p.GetIntValue().ToString(CultureInfo.InvariantCulture),
                3 => "double:"+p.GetDoubleValue().ToString("G17",CultureInfo.InvariantCulture),
                4 => "string:"+p.GetStringValue(),
                _ => null
            };
            if(v!=null)result[id]=v;
        }
        return new AuditState(placement,result,pinParameterPresent);
    }
    private void ObserveTestData(GuardRun g,IModel m,Dictionary<Guid,Item> current,DateTimeOffset now)
    {
        foreach(var id in new[]{g.Own,g.Foreign,g.Extra}.Where(id=>id!=Guid.Empty))
        {
            if(g.AuditUnavailable.Contains(id)||!current.TryGetValue(id,out var item))continue;
            try
            {
                var obj=m.GetObjects().GetById(item.Id);
                var read=ReadColumnAudit(obj);
                if(g.Audit.TryGetValue(id,out var prev))
                {
                    if(read.Placement!=prev.Placement)
                    {
                        g.PlacementChanges++;
                        var denied=!g.State.Policy.Can(id,Right.Move,now);
                        g.Report.Info($"PLACEMENT CHANGED {id} moveDeniedNow={denied} before={prev.Placement} after={read.Placement}; source unknown");
                        if(denied){g.Breaches++;g.Report.Check("Обнаружено изменение положения без права на момент опроса",false,id.ToString());NoticeGuard(g,"Guard: положение изменилось","Положение защищённого объекта изменилось. Это наблюдение, не доказательство конкретной команды.",true,now,new[]{id},Right.Move);}
                    }
                    var changed=prev.Parameters.Keys.Union(read.Parameters.Keys).Where(k=>prev.Parameters.GetValueOrDefault(k)!=read.Parameters.GetValueOrDefault(k)).ToArray();
                    if(changed.Length>0)
                    {
                        g.ParameterChanges++;
                        var denied=!g.State.Policy.Can(id,Right.Edit,now);
                        g.Report.Info($"PARAMETERS CHANGED {id} editDeniedNow={denied} ids={string.Join(",",changed)}; source unknown");
                        if(denied){g.Breaches++;g.Report.Check("Обнаружено изменение параметров без права на момент опроса",false,id.ToString());NoticeGuard(g,"Guard: параметры изменились","Изменились параметры защищённого объекта. Источник изменения неизвестен.",true,now,new[]{id},Right.Edit);}
                    }
                }
                else g.Report.Info($"AUDIT BASELINE {id} placement={read.Placement}; editable scalar parameters excluding Pinned={read.Parameters.Count}; Pinned metadata present={read.PinParameterPresent}");
                g.Audit[id]=read;
            }
            catch(Exception ex)
            {
                g.AuditUnavailable.Add(id);g.Report.Skip("Наблюдение placement/параметров "+id,ex.Message);
            }
        }
    }
}
