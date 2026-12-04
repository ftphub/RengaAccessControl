using IProject = Renga.IProject;
using IModel = Renga.IModel;

namespace RengaAccessControl;

public sealed partial class Plugin
{
    // Fixed property identifiers are shared by all clients. LAB only, not a trusted ACL.
    private static readonly Guid OwnerAuthor = new("381b20a4-4af4-4979-8499-602d14679ec0");
    private static readonly Guid OwnerSection = new("381b20a4-4af4-4979-8499-602d14679ec1");
    private static readonly Guid OwnerCreated = new("381b20a4-4af4-4979-8499-602d14679ec2");
    private static readonly (Guid Id,string Name)[] OwnerFields = {
        (OwnerAuthor,"RAC — Автор объекта"), (OwnerSection,"RAC — Раздел"), (OwnerCreated,"RAC — Дата создания UTC")
    };
    private static void RegisterOwnership(IProject p,Guid type)
    {
        var pm=p.PropertyManager;
        foreach(var field in OwnerFields)
        {
            if(!pm.IsPropertyRegistered(field.Id))
                pm.RegisterPropertyS(field.Id.ToString(),field.Name,Renga.PropertyType.PropertyType_String);
            else if(pm.GetPropertyType(field.Id)!=Renga.PropertyType.PropertyType_String || pm.GetPropertyName(field.Id)!=field.Name)
                throw new InvalidOperationException("Конфликт определения свойства: "+field.Id);
            if(!pm.IsPropertyAssignedToType(field.Id,type))pm.AssignPropertyToType(field.Id,type);
        }
    }
    private static string? ReadOwner(Renga.IModelObject o,Guid id)
    {
        var c=o.GetProperties();if(c==null||!c.Contains(id))return null;
        var prop=c.Get(id);return prop!=null&&prop.HasValue()?prop.GetStringValue():null;
    }
    private static void StampNewObject(Renga.IModelObject o,string author,string section)
    {
        // Call only from the known creation transaction. Never infer creator from a new GUID observed after sync.
        if(OwnerFields.Any(f=>!o.GetProperties().Contains(f.Id)||ReadOwner(o,f.Id)!=null))
            throw new InvalidOperationException("Свойство отсутствует или уже заполнено; перезапись автора запрещена.");
        var c=o.GetProperties();c.Get(OwnerAuthor).SetStringValue(author);
        c.Get(OwnerSection).SetStringValue(section);c.Get(OwnerCreated).SetStringValue(DateTimeOffset.UtcNow.ToString("O"));
    }
    private void OwnershipAutoTest()
    {
        var(p,m,s,before,level)=EmptyCommandContext();
        if(!Confirm("Только пустой локальный проект. Создаются тестовые свойства и две колонны с имитированными авторами АР/ВК. Закройте без сохранения. Продолжить?"))return;
        var r=new LabReport();
        try
        {
            (p,m,s,before,level)=EmptyCommandContext();
            if(OwnerFields.Any(f=>p.PropertyManager.IsPropertyRegistered(f.Id)))throw new InvalidOperationException("Откройте новый проект без свойств RAC.");
            Transaction(p,()=>RegisterOwnership(p,Renga.EntityTypes.Column));
            r.Check("Свойства зарегистрированы с постоянными GUID",OwnerFields.All(f=>p.PropertyManager.IsPropertyRegistered(f.Id)&&p.PropertyManager.IsPropertyAssignedToType(f.Id,Renga.EntityTypes.Column)));
            Guid a=Guid.Empty,b=Guid.Empty;
            Transaction(p,()=>{
                var own=NewColumn(m,level,0);a=own.UniqueId;StampNewObject(own,"LAB_AR","АР");
                var other=NewColumn(m,level,3000);b=other.UniqueId;StampNewObject(other,"LAB_VK","ВК");
            });
            var items=Snapshot(m);var oa=m.GetObjects().GetById(items[a].Id);var ob=m.GetObjects().GetById(items[b].Id);
            r.Info($"project={p.ProjectInfo.UniqueId}; model={m.Id}; own={a}; foreign={b}; simulated users only");
            r.Check("Автор/раздел заполнены автоматически в известной операции создания АР",ReadOwner(oa,OwnerAuthor)=="LAB_AR"&&ReadOwner(oa,OwnerSection)=="АР");
            r.Check("Автор/раздел заполнены автоматически в известной операции создания ВК",ReadOwner(ob,OwnerAuthor)=="LAB_VK"&&ReadOwner(ob,OwnerSection)=="ВК");
            r.Check("Дата создания читается после Apply",DateTimeOffset.TryParse(ReadOwner(oa,OwnerCreated),out _)&&DateTimeOffset.TryParse(ReadOwner(ob,OwnerCreated),out _));
            r.Check("Существующие объекты и pins не изменились",before.All(x=>items.TryGetValue(x.Key,out var i)&&i==x.Value)&&items.Count==before.Count+2&&!oa.Pinned&&!ob.Pinned);
            var policy=new Policy();policy.Sections[a]="АР";policy.Sections[b]="ВК";
            r.Check("Метки соответствуют независимой тестовой политике",ReadOwner(oa,OwnerSection)==policy.Section(a)&&ReadOwner(ob,OwnerSection)==policy.Section(b));
            var op=p.CreateOperation();op.Start();
            try
            {
                ob.GetProperties().Get(OwnerSection).SetStringValue("АР");
                r.Check("Подмена свойства не выдаёт право Delete",ReadOwner(ob,OwnerSection)=="АР"&&!policy.Can(b,Right.Delete,DateTimeOffset.UtcNow));
            }
            finally{op.Rollback();}
            var after=Snapshot(m);var fresh=m.GetObjects().GetById(after[b].Id);
            r.Check("Rollback подмены восстановил метку ВК",ReadOwner(fresh,OwnerSection)=="ВК"&&SameItems(items,after));
        }
        catch(Exception ex){r.Check("Ownership Auto",false,ex.ToString());}
        r.Skip("Автоматическая атрибуция штатного создания, копирования, импорта и синхронизации","Источник создания не установлен. Нельзя присваивать вошедшему пользователю удалённые/существующие объекты.");
        r.Skip("Сохранение/повторное открытие и обмен свойствами между ПК","Требуется отдельный тест; проект одноразовый.");
        r.Skip("Защита свойств и аутентификация","Свойства редактируемы; тестовая политика хранится отдельно, не является серверной ACL.");
        SaveCommandReport(r,"Ownership-Auto",true);
    }
    private void OwnershipInspect()
    {
        var(p,m,_)=Context();var selected=Selected(m);var r=new LabReport();
        r.Info($"project={p.ProjectInfo.UniqueId}; model={m.Id}; read only; metadata not authenticated");
        foreach(var i in selected)
        {
            var o=m.GetObjects().GetById(i.Id);
            r.Info($"{i.Guid} | author={ReadOwner(o,OwnerAuthor)??"(не задан)"} | section={ReadOwner(o,OwnerSection)??"(не задан)"} | created={ReadOwner(o,OwnerCreated)??"(не задан)"}");
        }
        r.Check("Чтение свойств выбранных объектов",selected.Count>0,$"count={selected.Count}");
        SaveCommandReport(r,"Ownership-Inspect",true);
    }
}
