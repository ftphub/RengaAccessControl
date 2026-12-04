using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;
using System.Drawing;
using IProject = Renga.IProject;
using IModel = Renga.IModel;

namespace RengaAccessControl;

// Central policy is a pilot operational control, not a Renga server ACL.
// Protect configuration and policy directory by Windows/SMB permissions.
public sealed partial class Plugin
{
    private static readonly JsonSerializerOptions RacJson=new(){WriteIndented=true,PropertyNameCaseInsensitive=true};
    private static (string Sid,string Name) RacIdentity(){using var i=WindowsIdentity.GetCurrent();return(i.User?.Value??throw new InvalidOperationException("Не определён SID Windows."),i.Name);}
    private RacConfig RacConfiguration()
    {
        var path=Path.Combine(folder,"RAC.config.json");
        if(!File.Exists(path))throw new InvalidOperationException("Создайте RAC.config.json по примеру в папке плагина (см. QUICKSTART.md)." );
        var c=ReadRacJson<RacConfig>(path);
        if(string.IsNullOrWhiteSpace(c.PolicyRoot)||!Path.IsPathFullyQualified(c.PolicyRoot))throw new InvalidOperationException("PolicyRoot: необходим абсолютный путь к общей папке.");
        if(c.AdministratorSids==null||c.AdministratorSids.Length==0)throw new InvalidOperationException("Не назначен SID администратора.");
        return c;
    }
    private static T ReadRacJson<T>(string path) where T:class
    {
        using var s=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        if(s.Length>16*1024*1024)throw new InvalidDataException("Слишком большой JSON: "+path);
        return JsonSerializer.Deserialize<T>(s,RacJson)??throw new InvalidDataException("Пустой JSON: "+path);
    }
    private static void AtomicRacJson<T>(string path,T value)
    {
        var tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{using(var s=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){JsonSerializer.Serialize(s,value,RacJson);s.Flush(true);}File.Move(tmp,path,true);}
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
    private static string RacKey(Guid p,Guid m)=>p.ToString("N")+"_"+m.ToString("N");
    private static string PolicyPath(RacConfig c,Guid p,Guid m)=>Path.Combine(c.PolicyRoot,"policies",RacKey(p,m)+".json");
    private static string InboxPath(RacConfig c,Guid p,Guid m)=>Path.Combine(c.PolicyRoot,"requests",RacKey(p,m));
    private static bool IsRacAdmin(RacConfig c,string sid)=>c.AdministratorSids.Contains(sid,StringComparer.OrdinalIgnoreCase);
    private static RacPolicyFile LoadRac(RacConfig c,Guid p,Guid m,bool create=false)
    {
        var path=PolicyPath(c,p,m);
        if(create&&!File.Exists(path))return new RacPolicyFile{ProjectId=p,ModelId=m};
        var file=ReadRacJson<RacPolicyFile>(path);
        if(file.Schema!=1||file.ProjectId!=p||file.ModelId!=m||file.Revision<0||file.Users==null||file.Objects==null||file.Grants==null||file.Reviewed==null)throw new InvalidDataException("Политика не соответствует проекту/модели или версии.");
        if(file.Objects.Any(x=>x.Key==Guid.Empty||x.Value==null||string.IsNullOrWhiteSpace(x.Value.Section))||file.Grants.Any(x=>x==null||x.Rights<=0||(x.Rights&~7)!=0))throw new InvalidDataException("Неверные правила в политике.");
        return file;
    }
    private static void ChangeRac(RacConfig c,Guid p,Guid m,Action<RacPolicyFile> change)
    {
        var identity=RacIdentity();if(!IsRacAdmin(c,identity.Sid))throw new UnauthorizedAccessException("Нет прав администратора RAC.");
        var path=PolicyPath(c,p,m);Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Exclusive writer lock; read latest revision only after lock acquired.
        using var l=new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var policy=LoadRac(c,p,m,true);change(policy);policy.Revision=checked(policy.Revision+1);AtomicRacJson(path,policy);
        Log($"POLICY WRITE {p}/{m} rev={policy.Revision} admin={identity.Sid}");
    }
    private static string? RacInput(string title,string label,string initial="")
    {
        using var f=RacUi.Window(title, "Настройка RAC", 620, 335);
        var t=new TextBox{Dock=DockStyle.Top,Text=initial};var ok=RacUi.Button("Применить",true);ok.DialogResult=DialogResult.OK;var cancel=RacUi.Button("Отмена");cancel.DialogResult=DialogResult.Cancel;
        var prompt=new Label{Text=label,Dock=DockStyle.Top,Height=48,ForeColor=RacUi.Muted};var row=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=48,FlowDirection=FlowDirection.RightToLeft};row.Controls.Add(cancel);row.Controls.Add(ok);
        f.Body.Controls.Add(t);f.Body.Controls.Add(prompt);f.Body.Controls.Add(row);f.AcceptButton=ok;f.CancelButton=cancel;
        return f.ShowDialog()==DialogResult.OK?t.Text.Trim():null;
    }
    private static string AccountSid(string name)=>name.StartsWith("S-1-",StringComparison.OrdinalIgnoreCase)?new SecurityIdentifier(name).Value:((SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier))).Value;
    private void RacIdentityInfo()
    {
        var i=RacIdentity(); var(p,m,_)=Context();
        string project=p.ProjectInfo.UniqueId.ToString("D"), model=m.Id.ToString("D");
        var msg=$"Windows: {i.Name}\nSID: {i.Sid}\nПроект: {project}\nМодель: {model}";
        using var f=RacUi.Window("Идентификация", "Данные для настройки прав доступа RAC", 790, 440);
        var table=new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=2, RowCount=5, Padding=new Padding(8) };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        TextBox AddField(int row,string label,string value)
        {
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
            table.Controls.Add(new Label { Text=label, Dock=DockStyle.Fill, TextAlign=ContentAlignment.MiddleLeft, ForeColor=RacUi.Muted },0,row);
            var field=new TextBox { Text=value, ReadOnly=true, Dock=DockStyle.Fill, BackColor=Color.White, ForeColor=RacUi.Ink, Margin=new Padding(3,6,3,6) };
            table.Controls.Add(field,1,row); return field;
        }
        AddField(0,"Windows",i.Name); var sid=AddField(1,"SID",i.Sid);
        AddField(2,"Проект",project); AddField(3,"Модель",model);
        table.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        var status=new Label { Text="Выделите значение или используйте кнопки копирования.", Dock=DockStyle.Fill, ForeColor=RacUi.Muted, TextAlign=ContentAlignment.MiddleLeft };
        table.Controls.Add(status,0,4); table.SetColumnSpan(status,2);
        var buttons=new FlowLayoutPanel { Dock=DockStyle.Bottom, Height=50, FlowDirection=FlowDirection.RightToLeft, WrapContents=false };
        var close=RacUi.Button("Закрыть"); close.DialogResult=DialogResult.Cancel;
        var all=RacUi.Button("Копировать всё"); var copy=RacUi.Button("Копировать SID",true);
        void CopyValue(string value,string label)
        {
            try { Clipboard.SetDataObject(value,true,5,100); status.Text=label+" — скопировано."; status.ForeColor=RacUi.Green; }
            catch(Exception ex) { status.Text="Не удалось скопировать. Выделите текст и нажмите Ctrl+C."; status.ForeColor=Color.Firebrick; Log("RAC CLIPBOARD: "+ex.Message); }
        }
        copy.Click+=(_,_)=>CopyValue(i.Sid,"SID"); all.Click+=(_,_)=>CopyValue(msg,"Все данные");
        buttons.Controls.Add(close); buttons.Controls.Add(all); buttons.Controls.Add(copy);
        f.Body.Controls.Add(table); f.Body.Controls.Add(buttons); f.CancelButton=close;
        f.Shown+=(_,_)=>{sid.Focus();sid.SelectAll();};
        Log(msg); f.ShowDialog();
    }
    private void RacAdmin()
    {
        var(p,m,_)=Context();var pid=p.ProjectInfo.UniqueId;var mid=m.Id;var c=RacConfiguration();var i=RacIdentity();
        if(!IsRacAdmin(c,i.Sid))throw new UnauthorizedAccessException("Учётная запись не назначена администратором RAC.");
        var selected=Selected(m).Select(x=>x.Guid).ToArray();
        using var f=RacUi.Window("Администрирование", "Управление центральной политикой · пилот", 960, 600);
        var info=new Label{Dock=DockStyle.Top,Height=67,Padding=new Padding(5),ForeColor=RacUi.Muted};
        var users=new ListBox{IntegralHeight=false,HorizontalScrollbar=true,BackColor=Color.White};var requests=new ListBox{IntegralHeight=false,HorizontalScrollbar=true,BackColor=Color.White};var queue=new List<RacRequest>();
        var objectList=new ListBox{IntegralHeight=false,HorizontalScrollbar=true,BackColor=Color.White};
        void Ensure(){var(p2,m2,_)=Context();if(p2.ProjectInfo.UniqueId!=pid||m2.Id!=mid)throw new InvalidOperationException("Проект изменился.");}
        void Refresh(){Ensure();var policy=LoadRac(c,pid,mid,true);info.Text=$"Ревизия: {policy.Revision}   •   Пользователи: {policy.Users.Count}   •   Объекты с правилами: {policy.Objects.Count}   •   Выделено: {selected.Length}\nПроект: {pid}\nПрава действуют только в командах RAC, не во всех штатных командах Renga.";
            users.Items.Clear();foreach(var u in policy.Users)users.Items.Add(u.Key+"  |  "+u.Value);
            objectList.Items.Clear();foreach(var id in selected)objectList.Items.Add(id+"  |  "+(policy.Objects.GetValueOrDefault(id)?.Section??"Не назначен"));
            queue.Clear();requests.Items.Clear();var path=InboxPath(c,pid,mid);if(!Directory.Exists(path))return;
            foreach(var file in Directory.EnumerateFiles(path,"*.json").Take(1000))try{var r=ReadRacJson<RacRequest>(file);if(!r.Valid()||r.ProjectId!=pid||r.ModelId!=mid||policy.Reviewed.Contains(r.RequestId)||queue.Any(x=>x.RequestId==r.RequestId))continue;queue.Add(r);requests.Items.Add($"{r.User} ({r.Sid}) | {(Right)r.Rights} | {r.ObjectId} | {r.Reason}");}catch(Exception ex){Log("REQUEST INVALID "+ex.Message);}}
        Button B(string text,Action action){var b=RacUi.Button(text);b.Click+=(_,_)=>{try{Ensure();action();Refresh();}catch(Exception ex){MessageBox.Show(ex.Message,"RAC",MessageBoxButtons.OK,MessageBoxIcon.Warning);}};return b;}
        var row1=RacUi.Row();row1.Controls.AddRange(new Control[]{B("Добавить / изменить пользователя",()=>{var name=RacInput("Пользователь","Учетная запись DOMAIN\\user или SID",i.Sid);if(string.IsNullOrWhiteSpace(name))return;var section=RacInput("Раздел","Раздел пользователя", "АР");if(string.IsNullOrWhiteSpace(section))return;var sid=AccountSid(name);ChangeRac(c,pid,mid,x=>x.Users[sid]=section);}),B("Удалить пользователя",()=>{if(users.SelectedItem is not string item)return;var sid=item.Split("  |  ")[0];ChangeRac(c,pid,mid,x=>{x.Users.Remove(sid);x.Grants.RemoveAll(g=>g.Sid==sid);});}),B("Создать политику / обновить",()=>ChangeRac(c,pid,mid,_=>{}))});
        var row2=RacUi.Row();row2.Controls.AddRange(new Control[]{B("Назначить выделенным раздел",()=>{if(selected.Length==0)throw new InvalidOperationException("Выделите объекты до открытия окна.");var section=RacInput("Принадлежность","Раздел выбранных объектов","ВК");if(string.IsNullOrWhiteSpace(section))return;var live=Snapshot(m);if(selected.Any(id=>!live.ContainsKey(id)))throw new InvalidOperationException("Выделенный объект исчез.");ChangeRac(c,pid,mid,x=>{foreach(var id in selected){if(!x.Objects.TryGetValue(id,out var rule))x.Objects[id]=rule=new RacRule();rule.Section=section;}});}),B("Снять назначение",()=>ChangeRac(c,pid,mid,x=>{foreach(var id in selected){x.Objects.Remove(id);x.Grants.RemoveAll(g=>g.ObjectId==id);}})),B("Выдать право на выделенные",()=>{if(selected.Length==0)throw new InvalidOperationException("Нет выделения.");var name=RacInput("Разрешение","Учетная запись DOMAIN\\user или SID");if(string.IsNullOrWhiteSpace(name))return;var sid=AccountSid(name);var rights=RacUi.ChooseRights("Выдача разрешения",4);if(!rights.HasValue)return;var bits=rights.Value;var duration=RacInput("Срок","Часы (1–8760)","1");if(!int.TryParse(duration,out var hours)||hours<1||hours>8760)throw new InvalidOperationException("Срок 1–8760 часов.");ChangeRac(c,pid,mid,x=>{if(!x.Users.ContainsKey(sid)||selected.Any(id=>!x.Objects.ContainsKey(id)))throw new InvalidOperationException("Пользователь или объект не назначен.");foreach(var id in selected)x.Grants.Add(new RacGrant{ObjectId=id,Sid=sid,Rights=bits,ExpiresUtc=DateTimeOffset.UtcNow.AddHours(hours)});});}),B("Отозвать права выделенных",()=>ChangeRac(c,pid,mid,x=>x.Grants.RemoveAll(g=>selected.Contains(g.ObjectId))))});
        var row3=RacUi.Row();row3.Controls.AddRange(new Control[]{B("Одобрить запрос на 1 час",()=>{if(requests.SelectedIndex<0)return;var r=queue[requests.SelectedIndex];if(!Snapshot(m).ContainsKey(r.ObjectId))throw new InvalidOperationException("Объект отсутствует.");if(MessageBox.Show($"Проверьте SID и причину. Выдать {(Right)r.Rights} для {r.Sid}?", "RAC",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;ChangeRac(c,pid,mid,x=>{if(!x.Users.ContainsKey(r.Sid)||!x.Objects.ContainsKey(r.ObjectId)||x.Reviewed.Contains(r.RequestId))throw new InvalidOperationException("Запрос не применим.");x.Grants.Add(new RacGrant{ObjectId=r.ObjectId,Sid=r.Sid,Rights=r.Rights,ExpiresUtc=DateTimeOffset.UtcNow.AddHours(1)});x.Reviewed.Add(r.RequestId);});}),B("Отклонить запрос",()=>{if(requests.SelectedIndex<0)return;var r=queue[requests.SelectedIndex];ChangeRac(c,pid,mid,x=>x.Reviewed.Add(r.RequestId));}),B("Обновить",()=>{})});
        var tabs=new TabControl{Dock=DockStyle.Fill};
        tabs.TabPages.Add(RacUi.Page("Пользователи", "Назначьте раздел каждому пользователю по SID Windows.",users,row1));
        tabs.TabPages.Add(RacUi.Page("Объекты и права", $"Выделено при открытии: {selected.Length}. Команды применяются к этому набору. Для смены выделения закройте окно.",objectList,row2));
        tabs.TabPages.Add(RacUi.Page("Запросы доступа", "Проверьте личность отправителя перед выдачей разрешения.",requests,row3));
        var bottom=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=48,FlowDirection=FlowDirection.RightToLeft,WrapContents=false};
        var close=RacUi.Button("Закрыть",true);close.DialogResult=DialogResult.Cancel;bottom.Controls.Add(close);
        f.Body.Controls.Add(tabs);f.Body.Controls.Add(bottom);f.Body.Controls.Add(info);f.CancelButton=close;Refresh();f.ShowDialog();
    }
    private void RacManagedRequest()=>RacManagedRequestFor(null,Right.Delete);
    private void RacManagedRequestFor(Guid[]? ids,Right initial)
    {
        var(p,m,_)=Context();var pid=p.ProjectInfo.UniqueId;var mid=m.Id;var c=RacConfiguration();var i=RacIdentity();var pol=LoadRac(c,pid,mid);
        if(!pol.Users.ContainsKey(i.Sid))throw new UnauthorizedAccessException("Пользователь не назначен в политике RAC.");
        var targets=ids??Selected(m).Select(x=>x.Guid).ToArray();if(targets.Length==0)throw new InvalidOperationException("Выберите объект.");
        var bits=RacUi.ChooseRights("Запрос прав",(int)initial);if(!bits.HasValue)return;var rights=bits.Value;
        var reason=RacInput("Запрос прав","Причина запроса");if(string.IsNullOrWhiteSpace(reason))return;
        var(p2,m2,_)=Context();if(p2.ProjectInfo.UniqueId!=pid||m2.Id!=mid)throw new InvalidOperationException("Проект изменился.");var live=Snapshot(m2);var path=InboxPath(c,pid,mid);if(!Directory.Exists(path))throw new DirectoryNotFoundException("Администратор должен создать папку запросов проекта: "+path);
        int count=0;foreach(var id in targets.Distinct().Where(id=>live.ContainsKey(id)&&pol.Objects.ContainsKey(id)&&!pol.Can(i.Sid,id,rights,DateTimeOffset.UtcNow))){var r=new RacRequest{ProjectId=pid,ModelId=mid,ObjectId=id,Sid=i.Sid,User=i.Name,Rights=rights,Reason=reason};AtomicRacJson(Path.Combine(path,r.RequestId.ToString("N")+".json"),r);count++;}Notify("RAC — запросы",$"Отправлено: {count}.");
    }
    private void RacManagedInspect()
    {
        var(p,m,_)=Context();var c=RacConfiguration();var i=RacIdentity();var pol=LoadRac(c,p.ProjectInfo.UniqueId,m.Id);var items=Selected(m);var now=DateTimeOffset.UtcNow;
        using var f=RacUi.Window("Мои права", $"{i.Name} · ревизия {pol.Revision} · раздел {pol.Users.GetValueOrDefault(i.Sid)??"не назначен"}", 950, 490);
        var table=new DataGridView{Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,AllowUserToResizeRows=false,RowHeadersVisible=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,BackgroundColor=Color.White,BorderStyle=BorderStyle.FixedSingle,SelectionMode=DataGridViewSelectionMode.FullRowSelect,MultiSelect=false,EnableHeadersVisualStyles=false};
        table.ColumnHeadersDefaultCellStyle.BackColor=RacUi.Green;table.ColumnHeadersDefaultCellStyle.ForeColor=Color.White;table.ColumnHeadersHeight=34;
        table.DefaultCellStyle.ForeColor=RacUi.Ink;table.AlternatingRowsDefaultCellStyle.BackColor=RacUi.Paper;table.RowTemplate.Height=30;
        foreach(var name in new[]{"GUID объекта","Раздел","Редактирование","Перемещение","Удаление"})table.Columns.Add(name,name);
        table.Columns[0].FillWeight=230;table.Columns[1].FillWeight=85;
        foreach(var o in items){int row=table.Rows.Add(o.Guid.ToString(),pol.Objects.GetValueOrDefault(o.Guid)?.Section??"Не назначен",pol.Can(i.Sid,o.Guid,1,now)?"Да":"Нет",pol.Can(i.Sid,o.Guid,2,now)?"Да":"Нет",pol.Can(i.Sid,o.Guid,4,now)?"Да":"Нет");for(int col=2;col<5;col++)table.Rows[row].Cells[col].Style.ForeColor=(string)table.Rows[row].Cells[col].Value=="Да"?RacUi.Green:Color.Firebrick;}
        var note=new Label{Dock=DockStyle.Top,Height=46,ForeColor=RacUi.Muted,Text=$"Выделено объектов: {items.Count}. Показаны права в командах RAC на момент открытия окна.",Padding=new Padding(3)};
        var close=RacUi.Button("Закрыть",true);close.Dock=DockStyle.Bottom;close.DialogResult=DialogResult.OK;
        f.Body.Controls.Add(table);f.Body.Controls.Add(close);f.Body.Controls.Add(note);f.AcceptButton=close;f.CancelButton=close;f.ShowDialog();
    }
    private void RacManagedDelete()
    {
        var(p,m,_)=Context();var pid=p.ProjectInfo.UniqueId;var mid=m.Id;var c=RacConfiguration();var i=RacIdentity();var pol=LoadRac(c,pid,mid);var all=Selected(m);var now=DateTimeOffset.UtcNow;
        // Columns tested in LAB; walls and fixtures require acceptance on disposable models.
        var allowed=all.Where(o=>RacSupportedType(o.Type)&&!o.Pinned&&pol.Can(i.Sid,o.Guid,4,now)).ToArray();var denied=all.Where(o=>!pol.Can(i.Sid,o.Guid,4,now)).Select(o=>o.Guid).ToArray();
        Action? request=denied.Length==0?null:()=>Run("RAC — запрос прав (общий)",()=>{var(p2,m2,_)=Context();if(p2.ProjectInfo.UniqueId!=pid||m2.Id!=mid)throw new InvalidOperationException("Проект изменился.");RacManagedRequestFor(denied,Right.Delete);});
        if(allowed.Length==0){Notify("RAC — Delete",$"Не удалено: {all.Count}. Поддерживаются колонны, стены и сантехнические приборы в тестовом режиме; права обязательны.",true,request);return;}
        if(!Confirm($"ПИЛОТ: удалить {allowed.Length} разрешённых объектов из {all.Count}? Только тестовая копия. Связи и полная геометрия не гарантированы."))return;
        var(p3,m3,_)=Context();if(p3.ProjectInfo.UniqueId!=pid||m3.Id!=mid||p3.HasActiveOperation()||!Selected(m3).Select(x=>x.Guid).ToHashSet().SetEquals(all.Select(x=>x.Guid)))throw new InvalidOperationException("Контекст или выделение изменилось.");
        var latest=LoadRac(c,pid,mid);if(latest.Revision!=pol.Revision)throw new InvalidOperationException("Политика обновилась, повторите действие.");
        RacMutation(p3,m3,c,latest,i.Sid,allowed,Right.Delete,()=>{
            foreach(var o in allowed){var live=Snapshot(m3);if(!live.TryGetValue(o.Guid,out var actual)||actual!=o)throw new InvalidOperationException("Объект изменился или удалён каскадно.");m3.DeleteObjectById(actual.Id);}
        });
        Log($"MANAGED DELETE user={i.Sid}; revision={latest.Revision}; allowed={string.Join(",",allowed.Select(x=>x.Guid))}");Notify("RAC — Delete",$"Удалено: {allowed.Length}. Не удалено: {all.Count-allowed.Length}.",all.Count>allowed.Length,request);
    }
    private void RacMetadata()
    {
        var(p,m,_)=Context();var pid=p.ProjectInfo.UniqueId;var mid=m.Id;var c=RacConfiguration();var i=RacIdentity();if(!IsRacAdmin(c,i.Sid))throw new UnauthorizedAccessException("Только администратор.");var policy=LoadRac(c,pid,mid);var items=Selected(m).Where(o=>policy.Objects.ContainsKey(o.Guid)).ToArray();if(items.Length==0)throw new InvalidOperationException("Выделите назначенные элементы.");
        if(!Confirm("Записать раздел из центральной политики в свойства выделенных объектов? Автор и дата не будут выдумываться или перезаписываться."))return;
        var(p2,m2,_)=Context();if(p2.ProjectInfo.UniqueId!=pid||m2.Id!=mid||p2.HasActiveOperation())throw new InvalidOperationException("Контекст изменился.");var live=Snapshot(m2);if(items.Any(x=>!live.TryGetValue(x.Guid,out var y)||x!=y))throw new InvalidOperationException("Объекты изменились.");var latest=LoadRac(c,pid,mid);if(latest.Revision!=policy.Revision)throw new InvalidOperationException("Политика обновилась.");
        Transaction(p2,()=>{foreach(var t in items.Select(o=>o.Type).Distinct())RegisterOwnership(p2,t);foreach(var o in items){var obj=m2.GetObjects().GetById(o.Id);var r=latest.Objects[o.Guid];var props=obj.GetProperties();props.Get(OwnerSection).SetStringValue(r.Section);
            if(!string.IsNullOrWhiteSpace(r.AuthorName)&&ReadOwner(obj,OwnerAuthor)==null)props.Get(OwnerAuthor).SetStringValue(r.AuthorName);
            if(r.CreatedUtc.HasValue&&ReadOwner(obj,OwnerCreated)==null)props.Get(OwnerCreated).SetStringValue(r.CreatedUtc.Value.ToString("O"));}});Notify("RAC — свойства",$"Обновлено: {items.Length}. Автор неизвестных объектов сохранён как есть.");
    }
    private void RacPolicySelfTest()
    {
        var r=new LabReport();var a=Guid.NewGuid();var b=Guid.NewGuid();var now=DateTimeOffset.UtcNow;var p=new RacPolicyFile{ProjectId=Guid.NewGuid(),ModelId=Guid.NewGuid()};p.Users["a"]="АР";p.Users["b"]="ВК";p.Objects[a]=new RacRule{Section="АР"};p.Objects[b]=new RacRule{Section="ВК"};
        r.Check("Свой раздел",p.Can("a",a,7,now));r.Check("Чужой раздел",!p.Can("a",b,4,now));r.Check("Неизвестный пользователь/объект",!p.Can("c",a,4,now)&&!p.Can("a",Guid.NewGuid(),4,now));p.Grants.Add(new RacGrant{Sid="a",ObjectId=b,Rights=2,ExpiresUtc=now.AddHours(1)});r.Check("Move-only",p.Can("a",b,2,now)&&!p.Can("a",b,4,now));p.Grants.Add(new RacGrant{Sid="a",ObjectId=b,Rights=4,ExpiresUtc=now.AddHours(1)});r.Check("Раздельные разрешения",p.Can("a",b,6,now)&&!p.Can("a",b,1,now));r.Check("Истечение",!p.Can("a",b,4,now.AddHours(2)));p.Grants.Clear();r.Check("Отзыв",!p.Can("a",b,2,now));var q=JsonSerializer.Deserialize<RacPolicyFile>(JsonSerializer.Serialize(p,RacJson),RacJson)!;r.Check("JSON roundtrip",q.ProjectId==p.ProjectId&&q.Can("a",a,7,now));r.Skip("Renga native commands","Не блокируются центральной политикой автоматически.");r.Skip("SMB / два ПК","Требуется ACL общей папки и проверка двух учетных записей.");SaveCommandReport(r,"Managed-Policy-Auto",true);
    }
}
