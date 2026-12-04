using System.Globalization;
using System.Windows.Forms;
using IProject = Renga.IProject;
using IModel = Renga.IModel;

namespace RengaAccessControl;

public sealed partial class Plugin
{
    private static bool RacSupportedType(Guid t)=>t==Renga.EntityTypes.Column||t==Renga.EntityTypes.Wall||t==Renga.EntityTypes.PlumbingFixture;
    private sealed record RacAudit(AuditState? Data,string Author,string Section,string Date);
    private static RacAudit RacReadAudit(Renga.IModelObject o)=>new(o is Renga.ILevelObject?ReadColumnAudit(o):null,ReadOwner(o,OwnerAuthor)??"",ReadOwner(o,OwnerSection)??"",ReadOwner(o,OwnerCreated)??"");
    private static bool RacSameAudit(RacAudit a,RacAudit b)=>a.Author==b.Author&&a.Section==b.Section&&a.Date==b.Date&&(a.Data==null?b.Data==null:b.Data!=null&&SameAudit(a.Data,b.Data));
    // Limited audit of every survivor's identity, pin, RAC properties, placement and scalar parameters on level objects.
    // No claim of complete geometric or style/dependency equivalence. Use disposable pilot only.
    private static void RacMutation(IProject p,IModel m,RacConfig c,RacPolicyFile policy,string sid,Item[] targets,Right right,Action body,Action? validateTarget=null)
    {
        if(p.HasActiveOperation())throw new InvalidOperationException("Активна другая операция.");
        var pid=p.ProjectInfo.UniqueId;var mid=m.Id;var ids=targets.Select(x=>x.Guid).ToHashSet();var before=Snapshot(m);
        if(targets.Length==0||targets.Any(x=>!before.TryGetValue(x.Guid,out var v)||v!=x||x.Pinned||!RacSupportedType(x.Type)))throw new InvalidOperationException("Цели операции изменились или не поддерживаются.");
        void Recheck(){var latest=LoadRac(c,pid,mid);if(latest.Revision!=policy.Revision||ids.Any(id=>!latest.Can(sid,id,(int)right,DateTimeOffset.UtcNow)))throw new UnauthorizedAccessException("Правила изменились, право истекло или отозвано.");}
        Recheck();var audits=before.Values.Where(o=>!ids.Contains(o.Guid)).ToDictionary(o=>o.Guid,o=>RacReadAudit(m.GetObjects().GetById(o.Id)));
        var expected=before.Where(x=>right!=Right.Delete||!ids.Contains(x.Key)).ToDictionary(x=>x.Key,x=>x.Value);
        void Verify(){var actual=Snapshot(m);if(!SameItems(expected,actual))throw new InvalidOperationException("Побочное изменение состава / ID / типа / pin.");foreach(var pair in audits)if(!RacSameAudit(pair.Value,RacReadAudit(m.GetObjects().GetById(actual[pair.Key].Id))))throw new InvalidOperationException("Побочное изменение наблюдаемых данных: "+pair.Key);validateTarget?.Invoke();}
        var op=p.CreateOperation();op.Start();bool committed=false;
        try{Recheck();body();Verify();Recheck();op.Apply();committed=true;}
        finally{if(!committed){try{op.Rollback();}catch(Exception ex){Log("MANAGED ROLLBACK FAILED "+ex);throw new InvalidOperationException("Rollback не подтверждён; не продолжайте работу с тестовой моделью.",ex);}}}
        try{Verify();}catch(Exception ex){Log("MANAGED POST APPLY ERROR "+ex);throw new InvalidOperationException("После Apply обнаружено расхождение. Не продолжайте работу и не синхронизируйте тестовую модель.",ex);}
    }
    private static double RacDouble(string text)=>double.TryParse(text.Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out var x)&&double.IsFinite(x)?x:throw new FormatException("Введите конечное число.");
    private void RacManagedMove()=>RacManagedChange(Right.Move);
    private void RacManagedEdit()=>RacManagedChange(Right.Edit);
    private void RacManagedChange(Right right)
    {
        var(p,m,_)=Context();var pid=p.ProjectInfo.UniqueId;var mid=m.Id;var c=RacConfiguration();var i=RacIdentity();var policy=LoadRac(c,pid,mid);var items=Selected(m);
        if(items.Count!=1)throw new InvalidOperationException("Для перемещения / изменения выделите один объект.");var target=items[0];
        if(!policy.Can(i.Sid,target.Guid,(int)right,DateTimeOffset.UtcNow)){Notify("RAC — нет права","Запросите разрешение на это действие.",true,()=>Run("RAC — запрос прав (общий)",()=>{var(p2,m2,_)=Context();if(p2.ProjectInfo.UniqueId!=pid||m2.Id!=mid)throw new InvalidOperationException("Проект изменился.");RacManagedRequestFor(new[]{target.Guid},right);}));return;}
        if(target.Pinned||!RacSupportedType(target.Type))throw new InvalidOperationException("Закреплённый или неподдерживаемый тип объекта.");
        var obj=m.GetObjects().GetById(target.Id);if(obj is not Renga.ILevelObject lo)throw new InvalidOperationException("Нет ILevelObject.");
        var baseline=ReadColumnAudit(obj);var orig=lo.GetPlacement().Origin;double dx=0,dy=0,dz=0;Guid parameter=Guid.Empty;string? input=null;int valueType=0;
        if(right==Right.Move){var text=RacInput("Перемещение","dX; dY; dZ (мм, через точку с запятой)","1000;0;0");if(text==null)return;var fields=text.Split(';');if(fields.Length!=3)throw new FormatException("Три координаты.");dx=RacDouble(fields[0]);dy=RacDouble(fields[1]);dz=RacDouble(fields[2]);if(dx==0&&dy==0&&dz==0)return;}
        else{
            using var f=new Form{Text="RAC — редактируемый скалярный параметр",Width=900,Height=440,StartPosition=FormStartPosition.CenterScreen};var list=new ListBox{Dock=DockStyle.Fill};var entries=baseline.Parameters.Where(x=>x.Value.StartsWith("int:")||x.Value.StartsWith("double:")||x.Value.StartsWith("bool:")||x.Value.StartsWith("string:")).ToArray();foreach(var entry in entries)list.Items.Add(entry.Key+"  |  "+entry.Value);var ok=new Button{Text="Выбрать",Dock=DockStyle.Bottom,DialogResult=DialogResult.OK};f.Controls.Add(list);f.Controls.Add(ok);f.AcceptButton=ok;if(f.ShowDialog()!=DialogResult.OK||list.SelectedIndex<0)return;parameter=entries[list.SelectedIndex].Key;var par=obj.GetParameters().Get(parameter);valueType=(int)par.ValueType;input=RacInput("Значение","Новое значение параметра "+parameter,entries[list.SelectedIndex].Value.Split(':',2)[1]);if(input==null)return;
        }
        if(!Confirm("ПИЛОТ: выполнить действие на одноразовой модели? Полная геометрия и зависимости не гарантированы."))return;
        var(p3,m3,_)=Context();if(p3.ProjectInfo.UniqueId!=pid||m3.Id!=mid||!Selected(m3).Select(x=>x.Guid).SequenceEqual(new[]{target.Guid}))throw new InvalidOperationException("Выделение или контекст изменились.");var fresh=m3.GetObjects().GetById(target.Id);if(!SameAudit(baseline,ReadColumnAudit(fresh)))throw new InvalidOperationException("Объект изменился.");
        RacMutation(p3,m3,c,policy,i.Sid,new[]{target},right,()=>{
            var o=m3.GetObjects().GetById(target.Id);if(right==Right.Move){var l=(Renga.ILevelObject)o;var placement=l.GetPlacement();placement.Move(new Renga.Vector3D{X=dx,Y=dy,Z=dz});l.SetPlacement(placement);}
            else{var par=o.GetParameters().Get(parameter);if(par.IsReadOnly||(int)par.ValueType!=valueType||parameter==AuditPinnedParameter)throw new InvalidOperationException("Параметр недоступен.");switch(valueType){case 1:par.SetBoolValue(bool.Parse(input!));break;case 2:par.SetIntValue(int.Parse(input!,CultureInfo.InvariantCulture));break;case 3:par.SetDoubleValue(RacDouble(input!));break;case 4:par.SetStringValue(input!);break;default:throw new InvalidOperationException("Тип не поддерживается.");}}
        },()=>{var o=m3.GetObjects().GetById(target.Id);if(right==Right.Move){var v=((Renga.ILevelObject)o).GetPlacement().Origin;if(Math.Abs(v.X-orig.X-dx)>0.001||Math.Abs(v.Y-orig.Y-dy)>0.001||Math.Abs(v.Z-orig.Z-dz)>0.001)throw new InvalidOperationException("Фактическое смещение не соответствует заданному.");}else{var par=o.GetParameters().Get(parameter);bool ok=valueType switch{1=>par.GetBoolValue()==bool.Parse(input!),2=>par.GetIntValue()==int.Parse(input!,CultureInfo.InvariantCulture),3=>Math.Abs(par.GetDoubleValue()-RacDouble(input!))<0.000001,4=>par.GetStringValue()==input,_=>false};if(!ok)throw new InvalidOperationException("Значение не подтверждено.");}});
        Log($"MANAGED {right} {target.Guid} user={i.Sid} rev={policy.Revision}");Notify("RAC — действие выполнено",right.ToString());
    }
    private void RacCreateOwnedColumn()
    {
        // Controlled creation is the only proven provenance path. Do not infer native creation from sync/Undo.
        var(p,m,_)=Context();var pid=p.ProjectInfo.UniqueId;var mid=m.Id;var c=RacConfiguration();var i=RacIdentity();var pol=LoadRac(c,pid,mid);
        if(!pol.Users.TryGetValue(i.Sid,out var section))throw new UnauthorizedAccessException("Нет назначенного раздела.");
        var levels=Snapshot(m).Values.Where(o=>o.Type==Renga.EntityTypes.Level).ToArray();if(levels.Length!=1)throw new InvalidOperationException("Тестовая команда требует ровно один уровень.");
        var input=RacInput("Создать колонну RAC","X (мм); Y = 10000 мм", "0");if(input==null)return;var x=RacDouble(input);if(!Confirm("Создать тестовую колонну со свойствами автора и раздела? Право на объект появляется после назначения администратором."))return;
        var(p2,m2,_)=Context();if(p2.ProjectInfo.UniqueId!=pid||m2.Id!=mid||p2.HasActiveOperation())throw new InvalidOperationException("Контекст изменился.");var current=LoadRac(c,pid,mid);if(current.Revision!=pol.Revision||!current.Users.TryGetValue(i.Sid,out var liveSection)||liveSection!=section)throw new UnauthorizedAccessException("Политика обновилась.");
        Guid created=Guid.Empty;Transaction(p2,()=>{RegisterOwnership(p2,Renga.EntityTypes.Column);var o=NewColumn(m2,levels[0].Id,x);StampNewObject(o,i.Name,section);created=o.UniqueId;});
        Log($"MANAGED CREATE {created} author={i.Sid} section={section}; pending assignment");Notify("RAC — колонна создана","Автор и раздел записаны. Администратор должен назначить права; свойства сами по себе не дают доступ.");
    }
    private void RacUnassigned()
    {
        var(p,m,_)=Context();var c=RacConfiguration();var pol=LoadRac(c,p.ProjectInfo.UniqueId,m.Id);var missing=Snapshot(m).Values.Where(o=>RacSupportedType(o.Type)&&!pol.Objects.ContainsKey(o.Guid)).ToArray();
        app!.Selection.SetSelectedObjects(missing.Select(o=>o.Id).ToArray());Notify("RAC — не назначено",$"Выделено {missing.Length} объектов. Авторство не присваивается по одному лишь новому GUID.",missing.Length>0);
    }
}
