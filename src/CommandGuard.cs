using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using IProject = Renga.IProject;
using IModel = Renga.IModel;

namespace RengaAccessControl;

public sealed partial class Plugin
{
    // LAB only: disposable, disconnected model, independent columns only.
    // No pin writes, no global hooks, no COM calls in native callbacks.
    private CommandRun? commandRun;
    private System.Windows.Forms.Timer? commandTimer;
    private sealed class CommandRun
    {
        public required Guid ProjectId, ModelId, Own, Foreign;
        public required Session State;
        public required Dictionary<Guid,Item> Expected;
        public readonly LabReport Report=new();
        public readonly HashSet<Guid> Targets=new();
        public readonly HashSet<Guid> DeniedMissing=new();
        public readonly Dictionary<Guid,AuditState> Audits=new();
        public readonly List<(object Source, System.Reflection.EventInfo Event, Delegate Handler)> Subscriptions=new();
        public object? AppSource;
        public Renga.SelectionEventSource? SelectionSource;
        public DeleteHook? Hook;
        public long SelectionEpoch;
        public long CachedEpoch=-1, CachedStamp;
        public int[] CachedIds=Array.Empty<int>();
        public string CachedRole="";
        public volatile bool Closing;
        public IntPtr Focus;
        public IntPtr Root;
        public int FocusChanges;
        public long ArmAt, Deadline;
        public int CountDelete, CountRejected, CountProcessed, CountMixed, CountDeniedOnly, CountBypass, CountOtherShortcuts;
        public PendingDelete? Pending;
    }
    private sealed record PendingDelete(int[] Ids,long Epoch,long Stamp,string Role);
    private static bool CommandGuardMenuAllowed(string n)=>n is "Command — состояние" or "Command — остановить и создать ZIP" or "Открыть папку отчётов" or "RAC LAB — настройки" or "RAC — запрос доступа";

    private static bool SameItems(Dictionary<Guid,Item> a,Dictionary<Guid,Item> b)=>a.Count==b.Count&&a.All(x=>b.TryGetValue(x.Key,out var item)&&item==x.Value);
    private static bool SameAudit(AuditState a,AuditState b)=>a.Placement==b.Placement&&a.Parameters.Count==b.Parameters.Count&&a.Parameters.All(x=>b.Parameters.TryGetValue(x.Key,out var v)&&v==x.Value);
    private static (Item[] Allowed,Item[] Denied) SplitDelete(IEnumerable<Item> selected,Policy policy,HashSet<Guid> targets,DateTimeOffset now)
    {
        var all=selected.ToArray();
        var allowed=all.Where(o=>targets.Contains(o.Guid)&&o.Type==Renga.EntityTypes.Column&&!o.Pinned&&policy.Can(o.Guid,Right.Delete,now)).ToArray();
        return (allowed,all.Except(allowed).ToArray());
    }
    private (IProject Project,IModel Model,Session State,Dictionary<Guid,Item> Baseline,int Level) EmptyCommandContext()
    {
        var(p,m,s)=Context();LocalOnly(app!);
        if(p.Shared||p.HasFile()||p.HasActiveOperation())throw new InvalidOperationException("Нужен новый несохранённый, неопубликованный проект без активной операции.");
        var before=Snapshot(m);
        if(before.Values.Any(x=>x.Type!=Renga.EntityTypes.Level&&x.Type!=Renga.EntityTypes.UndefinedObject))throw new InvalidOperationException("Откройте новый пустой локальный проект.");
        var level=before.Values.FirstOrDefault(x=>x.Type==Renga.EntityTypes.Level)??throw new InvalidOperationException("Нет уровня.");
        return(p,m,s,before,level.Id);
    }
    private static (Guid Own,Guid Foreign) MakeCommandColumns(IProject p,IModel m,Dictionary<Guid,Item> baseline,int level)
    {
        Guid own=Guid.Empty,foreign=Guid.Empty;
        Transaction(p,()=>{
            var a=NewColumn(m,level,0);var b=NewColumn(m,level,3000);
            own=a.UniqueId;foreign=b.UniqueId;
            if(own==Guid.Empty||foreign==Guid.Empty||own==foreign||baseline.ContainsKey(own)||baseline.ContainsKey(foreign)||a.Pinned||b.Pinned)throw new InvalidOperationException("Ожидались независимые незакреплённые колонны.");
        });
        var after=Snapshot(m);
        if(!after.Keys.ToHashSet().SetEquals(baseline.Keys.Append(own).Append(foreign))||!baseline.All(x=>after.TryGetValue(x.Key,out var i)&&i==x.Value))throw new InvalidOperationException("Неожиданный состав модели после подготовки.");
        return(own,foreign);
    }
    // Pre-Apply validation of all survivor IDs/types/pins + limited column audit.
    // Not a general-purpose geometry or dependency checker. No undo of external operations.
    private static void ExecuteCommandDelete(IProject p,IModel m,Policy policy,HashSet<Guid> targets,Item[] allowed,bool commit)
    {
        if(allowed.Length==0)return;
        var before=Snapshot(m);var expected=allowed.Select(x=>x.Guid).ToHashSet();
        if(!allowed.All(x=>before.TryGetValue(x.Guid,out var item)&&item==x&&SplitDelete(new[]{item},policy,targets,DateTimeOffset.UtcNow).Allowed.Length==1))throw new InvalidOperationException("Состав или право изменилось.");
        var audit=before.Values.Where(x=>targets.Contains(x.Guid)&&!expected.Contains(x.Guid)).ToDictionary(x=>x.Guid,x=>ReadColumnAudit(m.GetObjects().GetById(x.Id)));
        var op=p.CreateOperation();op.Start();bool finished=false;
        try
        {
            foreach(var id in expected)
            {
                var current=Snapshot(m);
                if(!current.TryGetValue(id,out var item)||SplitDelete(new[]{item},policy,targets,DateTimeOffset.UtcNow).Allowed.Length!=1)throw new InvalidOperationException("Объект/право изменилось перед удалением.");
                m.DeleteObjectById(item.Id);
            }
            var after=Snapshot(m);
            var survivor=before.Where(x=>!expected.Contains(x.Key)).ToDictionary(x=>x.Key,x=>x.Value);
            if(!SameItems(survivor,after)||audit.Any(x=>!SameAudit(x.Value,ReadColumnAudit(m.GetObjects().GetById(after[x.Key].Id)))))throw new InvalidOperationException("Побочное изменение состава или наблюдаемых параметров. Rollback.");
            if(commit){op.Apply();finished=true;}
            else {op.Rollback();finished=true;}
        }
        finally {if(!finished)op.Rollback();}
        if(!commit&&!SameItems(before,Snapshot(m)))throw new InvalidOperationException("Rollback не подтверждён.");
        if(commit)
        {
            var after=Snapshot(m);var survivor=before.Where(x=>!expected.Contains(x.Key)).ToDictionary(x=>x.Key,x=>x.Value);
            if(!SameItems(survivor,after)||audit.Any(x=>!SameAudit(x.Value,ReadColumnAudit(m.GetObjects().GetById(after[x.Key].Id)))))throw new InvalidOperationException("После Apply обнаружено расхождение. Не сохраняйте проект; автоматический Undo не выполняется.");
        }
    }
    private void CommandAutoTest()
    {
        var(p,m,s,before,level)=EmptyCommandContext();
        if(!Confirm("Автотест создаст две независимые незакреплённые колонны. Удаление проверяется внутри операции с Rollback. После теста закройте проект без сохранения. Продолжить?"))return;
        var r=new LabReport();
        try
        {
            (p,m,s,before,level)=EmptyCommandContext();
            var (own,foreign)=MakeCommandColumns(p,m,before,level);var targets=new HashSet<Guid>{own,foreign};
            var initial=Snapshot(m);var a=initial[own];var b=initial[foreign];var policy=new Policy();policy.Sections[own]="АР";policy.Sections[foreign]="ВК";
            r.Info($"Renga={app!.VersionS}; project={p.ProjectInfo.UniqueId}; model={m.Id}; own={own}; foreign={foreign}; connected={app.ConnectedToServer}");
            r.Check("Созданы незакреплённые колонны АР/ВК",!a.Pinned&&!b.Pinned);
            var split=SplitDelete(new[]{a,b},policy,targets,DateTimeOffset.UtcNow);
            r.Check("Смешанное выделение: разрешён только АР",split.Allowed.SequenceEqual(new[]{a})&&split.Denied.SequenceEqual(new[]{b}));
            r.Check("Чужой объект: Delete запрещён",SplitDelete(new[]{b},policy,targets,DateTimeOffset.UtcNow).Allowed.Length==0);
            r.Check("Не назначенный объект/уровень не удаляется",SplitDelete(before.Values,policy,targets,DateTimeOffset.UtcNow).Allowed.Length==0);
            r.Check("Исходный pin не обходится",SplitDelete(new[]{a with{Pinned=true}},policy,targets,DateTimeOffset.UtcNow).Allowed.Length==0);
            ExecuteCommandDelete(p,m,policy,targets,split.Allowed,false);
            r.Check("RAC pipeline: удаление АР, сохранение ВК, Rollback",SameItems(initial,Snapshot(m)));
            policy.Grants[(foreign,"АР")]=new Grant(Right.Move,DateTimeOffset.UtcNow.AddMinutes(1));
            r.Check("Move-only не разрешает Delete",SplitDelete(new[]{b},policy,targets,DateTimeOffset.UtcNow).Allowed.Length==0);
            policy.Grants[(foreign,"АР")]=new Grant(Right.Delete,DateTimeOffset.UtcNow.AddMinutes(1));
            r.Check("Delete-only разрешает удаление без Edit/Move",SplitDelete(new[]{b},policy,targets,DateTimeOffset.UtcNow).Allowed.Length==1&&!policy.Can(foreign,Right.Edit,DateTimeOffset.UtcNow)&&!policy.Can(foreign,Right.Move,DateTimeOffset.UtcNow));
            ExecuteCommandDelete(p,m,policy,targets,new[]{b},false);r.Check("Delete-only: pipeline и Rollback",SameItems(initial,Snapshot(m)));
            policy.Grants[(foreign,"АР")]=new Grant(Right.Delete,DateTimeOffset.UtcNow.AddSeconds(-1));
            r.Check("Истекшее разрешение отклонено",SplitDelete(new[]{b},policy,targets,DateTimeOffset.UtcNow).Allowed.Length==0);
            policy.Grants.Clear();r.Check("Отзыв разрешения",SplitDelete(new[]{b},policy,targets,DateTimeOffset.UtcNow).Allowed.Length==0);
            r.Check("Ни одного изменения pins или состава после тестов",SameItems(initial,Snapshot(m)));
            app.Selection.SetSelectedObjects(new[]{a.Id,b.Id});r.Check("Смешанное выделение доступно без pin",app.Selection.GetSelectedObjects().Cast<int>().ToHashSet().SetEquals(new[]{a.Id,b.Id}));
        }
        catch(Exception ex){r.Check("Command Auto",false,ex.ToString());}
        r.Skip("Реальный перехват Delete","Проверяется ручным испытанием; клавиши не эмулируются.");
        r.Skip("Контекстное меню, Qt, перемещение, Undo/Redo, прямой API, сервер","Не защищены этим pipeline.");
        SaveCommandReport(r,"Command-Auto",true);
    }
    private void CommandManualTest()
    {
        var(p,m,s,before,level)=EmptyCommandContext();
        if(!Confirm("Только новый пустой локальный проект! Будут созданы две незакреплённые колонны. Перехват Delete — эксперимент на текущем UI-потоке. После уведомления за 30 секунд щёлкните в 3D-вид по колонне ВК. Не работайте с полями ввода, не переключайте проект, не сохраняйте модель. Продолжить?"))return;
        (p,m,s,before,level)=EmptyCommandContext();
        var (own,foreign)=MakeCommandColumns(p,m,before,level);var initial=Snapshot(m);
        s.Policy.Sections.Clear();s.Policy.Grants.Clear();s.Policy.Requests.Clear();s.Policy.UserSection="АР";s.Policy.Sections[own]="АР";s.Policy.Sections[foreign]="ВК";
        var g=new CommandRun{ProjectId=p.ProjectInfo.UniqueId,ModelId=m.Id,Own=own,Foreign=foreign,State=s,Expected=initial,ArmAt=Stopwatch.GetTimestamp(),Deadline=Stopwatch.GetTimestamp()+Stopwatch.Frequency*240};
        g.Targets.UnionWith(new[]{own,foreign});
        foreach(var id in g.Targets)g.Audits[id]=ReadColumnAudit(m.GetObjects().GetById(initial[id].Id));
        commandRun=g;
        g.Report.Info($"MANUAL local-only; Renga={app!.VersionS}; project={g.ProjectId}; model={g.ModelId}; own={own}; foreign={foreign}; own X=0; foreign X=3000; no pin writes");
        try
        {
            g.SelectionSource=new Renga.SelectionEventSource(app.Selection);
            g.SelectionSource.ModelSelectionChanged+=(_,_)=>System.Threading.Interlocked.Increment(ref g.SelectionEpoch);
            // Same lifecycle helper as the tested collaboration observer; callbacks flag only.
            g.AppSource=CreateEventSource("ApplicationEventSource",app);
            BindCommandClose(g,"BeforeProjectClose");BindCommandClose(g,"BeforeApplicationClose");
            app.Selection.SetSelectedObjects(new[]{initial[foreign].Id});
            g.Report.Check("Две колонны без закрепления",!initial[own].Pinned&&!initial[foreign].Pinned);
            commandTimer=new System.Windows.Forms.Timer{Interval=50};commandTimer.Tick+=(_,_)=>CommandTick(g);commandTimer.Start();
            Notify("Command LAB — подготовка","Щёлкните по колонне ВК (уже выделена) в 3D-виде в течение 30 секунд. Затем дождитесь уведомления «Перехват активен».");
        }
        catch(Exception ex){g.Report.Check("Подготовка перехвата",false,ex.ToString());StopCommand("Ошибка подготовки");}
    }
    private void BindCommandClose(CommandRun g,string eventName)
    {
        var source=g.AppSource!;var ev=source.GetType().GetEvent(eventName)??throw new InvalidOperationException("Нет события "+eventName);
        // Reuse expression-based event adapter from collaboration observer pattern.
        var invoke=ev.EventHandlerType!.GetMethod("Invoke")!;
        if(invoke.ReturnType!=typeof(void)||invoke.GetParameters().Any(x=>x.ParameterType.IsByRef))throw new NotSupportedException("Unsupported event signature");
        var pars=invoke.GetParameters().Select(x=>System.Linq.Expressions.Expression.Parameter(x.ParameterType,x.Name)).ToArray();
        System.Action closing=()=>{g.Closing=true;g.Hook?.Disable();};
        var body=System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(closing));
        var handler=System.Linq.Expressions.Expression.Lambda(ev.EventHandlerType,body,pars).Compile();ev.AddEventHandler(source,handler);g.Subscriptions.Add((source,ev,handler));
    }
    private void CommandTick(CommandRun g)
    {
        if(commandRun!=g||commandBusy)return;
        commandBusy=true;
        try
        {
            if(g.Closing||app==null||app.ConnectedToServer||Stopwatch.GetTimestamp()>=g.Deadline){StopCommand("Контекст закрыт/сетевой либо истёк лимит времени");return;}
            var(p,m,s)=Context();if(p.Shared||p.HasFile()||p.ProjectInfo.UniqueId!=g.ProjectId||m.Id!=g.ModelId||s!=g.State){StopCommand("Контекст изменился");return;}
            var current=Snapshot(m);
            if(!SameItems(current,g.Expected))
            {
                var lost=g.Expected.Keys.Except(current.Keys).ToArray();
                g.CountBypass++;foreach(var id in lost.Where(id=>!s.Policy.Can(id,Right.Delete,DateTimeOffset.UtcNow)))g.DeniedMissing.Add(id);
                g.Report.Check("Изменение состава/ID/типа/pins вне pipeline",false,$"missing={string.Join(",",lost)}; added={string.Join(",",current.Keys.Except(g.Expected.Keys))}; source unknown");
                StopCommand("Обнаружено внешнее изменение; тест остановлен. Не сохраняйте проект.");return;
            }
            foreach(var item in current.Values.Where(x=>g.Targets.Contains(x.Guid)))
            {
                var audit=ReadColumnAudit(m.GetObjects().GetById(item.Id));
                if(g.Audits.TryGetValue(item.Guid,out var old)&&!SameAudit(old,audit))
                {
                    var now=DateTimeOffset.UtcNow;bool move=old.Placement!=audit.Placement;
                    bool edit=old.Parameters.Count!=audit.Parameters.Count||old.Parameters.Any(x=>!audit.Parameters.TryGetValue(x.Key,out var value)||value!=x.Value);
                    bool denied=(move&&!s.Policy.Can(item.Guid,Right.Move,now))||(edit&&!s.Policy.Can(item.Guid,Right.Edit,now));
                    g.Report.Info($"AUDIT external change {item.Guid}; move={move}; edit={edit}; deniedAtPoll={denied}; source unknown");
                    if(denied){g.Report.Check("Изменение без права на момент опроса (не предотвращение)",false,item.Guid.ToString());StopCommand("Обнаружено изменение защищённого объекта");return;}
                }
                g.Audits[item.Guid]=audit;
            }
            if(g.Hook==null)
            {
                if(Stopwatch.GetElapsedTime(g.ArmAt).TotalSeconds<5)return;
                var focus=DeleteHook.CurrentFocus();
                if(focus==IntPtr.Zero||!DeleteHook.IsHostFocus(focus)){
                    if(Stopwatch.GetElapsedTime(g.ArmAt).TotalSeconds>30)throw new InvalidOperationException("Не удалось определить 3D-окно Renga за 30 секунд.");
                    return;
                }
                g.Root=DeleteHook.RootWindow(focus);
                g.Focus=focus;g.Hook=new DeleteHook(g);g.Report.Check("WH_GETMESSAGE установлен на текущем потоке",true,$"focus=0x{focus.ToInt64():X}; class={DeleteHook.ClassName(focus)}; only plain Delete");
                Notify("Command LAB — перехват активен","Delete проверяется в основном Qt-окне тестового проекта. Сначала удалите ВК, затем выделите обе колонны и нажмите Delete. Не сохраняйте модель.");
            }
            if(g.Pending is { } pending)
            {
                if(p.HasActiveOperation()){g.Pending=null;g.CountRejected++;g.Report.Info("DELETE cancelled: active operation");return;}
                g.Pending=null;
                var ids=app.Selection.GetSelectedObjects().Cast<int>().OrderBy(x=>x).ToArray();
                if(!DeleteHook.IsHostFocus(DeleteHook.CurrentFocus())||DeleteHook.RootWindow(DeleteHook.CurrentFocus())!=g.Root||pending.Epoch!=System.Threading.Interlocked.Read(ref g.SelectionEpoch)||!ids.SequenceEqual(pending.Ids)||pending.Role!=s.Policy.UserSection||Stopwatch.GetElapsedTime(pending.Stamp).TotalMilliseconds>1000)
                {
                    g.CountRejected++;g.Report.Info("DELETE cancelled: stale selection/focus/role or delay; native message suppressed");Notify("RAC — Delete отменён","Выделение или контекст изменились. Повторите Delete.",true);
                }
                else
                {
                    var selected=current.Values.Where(x=>ids.Contains(x.Id)).ToArray();
                    if(selected.Length!=ids.Length||selected.Any(x=>!g.Targets.Contains(x.Guid)))throw new InvalidOperationException("Выделение вне тестовой пары. Удаление отменено.");
                    var split=SplitDelete(selected,s.Policy,g.Targets,DateTimeOffset.UtcNow);
                    g.CountProcessed++;g.Report.Info($"DELETE preflight allowed={string.Join(",",split.Allowed.Select(x=>x.Guid))}; denied={string.Join(",",split.Denied.Select(x=>x.Guid))}; role={s.Policy.UserSection}");
                    if(split.Allowed.Length>0)ExecuteCommandDelete(p,m,s.Policy,g.Targets,split.Allowed,true);
                    var expected=current.Where(x=>!split.Allowed.Any(a=>a.Guid==x.Key)).ToDictionary(x=>x.Key,x=>x.Value);
                    var after=Snapshot(m);if(!SameItems(expected,after))throw new InvalidOperationException("После Delete результат не совпадает с планом.");g.Expected=after;
                    foreach(var id in split.Allowed.Select(x=>x.Guid))g.Audits.Remove(id);
                    if(split.Allowed.Length>0&&split.Denied.Length>0){g.CountMixed++;g.Report.Check("Перехваченный Delete: разрешённые удалены, запрещённые сохранены без pin",true);}
                    else if(split.Allowed.Length==0&&split.Denied.Length>0){g.CountDeniedOnly++;g.Report.Check("Перехваченный Delete: чужие объекты сохранены без pin",true);}
                    else if(split.Allowed.Length>0)g.Report.Check("Перехваченный Delete: выполнена разрешённая операция",true);
                    else g.Report.Info("DELETE: empty selection; no operation");
                    var denied=split.Denied.Where(x=>!s.Policy.Can(x.Guid,Right.Delete,DateTimeOffset.UtcNow)).Select(x=>x.Guid).ToArray();
                    System.Action? request=denied.Length==0?null:()=>Run("RAC — запрос доступа",()=>{if(commandRun!=g)throw new InvalidOperationException("Сеанс завершён.");var(p2,m2,_)=Context();if(p2.ProjectInfo.UniqueId!=g.ProjectId||m2.Id!=g.ModelId)throw new InvalidOperationException("Проект изменился.");RequestFor(denied,Right.Delete);});
                    Notify("RAC — результат Delete",$"Удалено: {split.Allowed.Length}. Не удалено: {split.Denied.Length}. Закрепление не менялось.",split.Denied.Length>0,request);
                }
            }
            var epoch=System.Threading.Interlocked.Read(ref g.SelectionEpoch);
            var cache=app.Selection.GetSelectedObjects().Cast<int>().OrderBy(x=>x).ToArray();
            if(epoch==System.Threading.Interlocked.Read(ref g.SelectionEpoch)){g.CachedIds=cache;g.CachedEpoch=epoch;g.CachedRole=s.Policy.UserSection;g.CachedStamp=Stopwatch.GetTimestamp();}
        }
        catch(Exception ex){g.Report.Check("Command Guard",false,ex.ToString());StopCommand("Ошибка; тест остановлен");}
        finally{commandBusy=false;}
    }
    private void CommandStatus()
    {
        var g=commandRun??throw new InvalidOperationException("Command LAB не запущен.");
        Notify("Command LAB",$"Перехват: {g.Hook!=null}; Delete: {g.CountDelete}; выполнено: {g.CountProcessed}; смешанных: {g.CountMixed}; чужих сохранено: {g.CountDeniedOnly}; обходов: {g.CountBypass}.");
    }
    private void StopCommand(string reason,bool show=true)
    {
        commandTimer?.Stop();commandTimer?.Dispose();commandTimer=null;
        var g=commandRun;if(g==null)return;commandRun=null;g.Closing=true;g.Pending=null;
        try{g.Hook?.Dispose();}catch(Exception ex){g.Report.Check("Снятие hook",false,ex.Message);}
        try{g.SelectionSource?.Dispose();}catch(Exception ex){g.Report.Info("Selection unsubscribe: "+ex.Message);}
        foreach(var x in g.Subscriptions)try{x.Event.RemoveEventHandler(x.Source,x.Handler);}catch(Exception ex){g.Report.Info("App unsubscribe: "+ex.Message);}
        try{if(g.AppSource is IDisposable d)d.Dispose();}catch(Exception ex){g.Report.Info("App source dispose: "+ex.Message);}
        g.Report.Info($"STOP {reason}; keydowns suppressed={g.CountDelete}; processed={g.CountProcessed}; rejected={g.CountRejected}; mixed={g.CountMixed}; deniedOnly={g.CountDeniedOnly}; externalChanges={g.CountBypass}; deniedMissing={g.DeniedMissing.Count}; observed Ctrl+X/Z/Y={g.CountOtherShortcuts}; focusChanges={g.FocusChanges}");
        if(g.CountDeniedOnly==0)g.Report.Skip("Чужой Delete","Нет подтверждённого перехваченного действия.");
        if(g.CountMixed==0)g.Report.Skip("Смешанный Delete","Нет подтверждённого перехваченного действия.");
        g.Report.Skip("Контекстное меню, Qt, изменение параметров, перемещение, Undo/Redo, Ctrl+X и API","Не блокируются. Ctrl+X/Z/Y только счётчики.");
        g.Report.Skip("Совместная работа и строгая ACL","Эксперимент только на локальном проекте; модель не сохранять.");
        SaveCommandReport(g.Report,"Command-Manual",show);
    }
    private void SaveCommandReport(LabReport r,string kind,bool show)
    {
        try
        {
            var txt=r.Save(kind);var zip=Path.ChangeExtension(txt,".zip");
            using(var z=ZipFile.Open(zip,ZipArchiveMode.Create))z.CreateEntryFromFile(txt,"report.txt");
            Log("COMMAND ZIP="+zip);if(show)Notify("Command LAB — отчёт",$"PASS {r.Passed} / FAIL {r.Failed} / SKIP {r.Skipped}. ZIP в Reports. Закройте без сохранения.",r.Failed>0);
        }
        catch(Exception ex){Log("COMMAND REPORT ERROR "+ex);if(show)Notify("Ошибка отчёта",ex.Message,true);}
    }
    private sealed class DeleteHook:IDisposable
    {
        private readonly CommandRun g;private readonly HookProc proc;private IntPtr handle;private volatile bool disabled;
        private static readonly List<DeleteHook> Retained=new();
        public DeleteHook(CommandRun run){g=run;proc=Hook;handle=SetWindowsHookExW(3,proc,IntPtr.Zero,GetCurrentThreadId());if(handle==IntPtr.Zero)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());}
        public void Disable()=>disabled=true;
        private IntPtr Hook(int code,IntPtr wParam,IntPtr lParam)
        {
            // Call next hook first, then inspect the final message. Only PM_REMOVE; exact HWND and focus.
            var result=CallNextHookEx(handle,code,wParam,lParam);
            try
            {
                if(disabled||g.Closing||code!=0||wParam!=new IntPtr(1)||lParam==IntPtr.Zero)return result;
                var msg=Marshal.PtrToStructure<NativeMessage>(lParam);
                var currentFocus=GetFocus();
                if(!IsHostFocus(currentFocus)||RootWindow(currentFocus)!=g.Root||RootWindow(msg.Hwnd)!=g.Root)return result;
                if(currentFocus!=g.Focus){g.Focus=currentFocus;g.FocusChanges++;}
                var key=msg.WParam.ToUInt64();bool ctrl=(GetKeyState(0x11)&0x8000)!=0,shift=(GetKeyState(0x10)&0x8000)!=0,alt=(GetKeyState(0x12)&0x8000)!=0;
                if(msg.Message==0x100&&ctrl&&(key is 0x58 or 0x5A or 0x59)){g.CountOtherShortcuts++;return result;}
                if(key!=0x2E||(msg.Message!=0x100&&msg.Message!=0x101)||ctrl||shift||alt)return result;
                bool down=msg.Message==0x100;
                bool repeat=(msg.LParam.ToInt64() & (1L<<30))!=0;
                // WM_NULL is documented for suppressing a removed message. No COM, I/O or UI here.
                msg.Message=0;msg.WParam=UIntPtr.Zero;msg.LParam=IntPtr.Zero;Marshal.StructureToPtr(msg,lParam,false);
                if(down){g.CountDelete++;if(!repeat&&g.Pending==null)g.Pending=new PendingDelete(g.CachedIds,g.CachedEpoch,g.CachedStamp,g.CachedRole);}
            }catch{/* never throw across the native callback */}
            return result;
        }
        public static IntPtr CurrentFocus()=>GetFocus();
        public static IntPtr RootWindow(IntPtr hwnd)=>hwnd==IntPtr.Zero?IntPtr.Zero:GetAncestor(hwnd,2);
        public static string ClassName(IntPtr hwnd){var b=new StringBuilder(256);GetClassNameW(hwnd,b,b.Capacity);return b.ToString();}
        public static bool IsHostFocus(IntPtr hwnd)
        {
            if(hwnd==IntPtr.Zero||!IsWindow(hwnd))return false;
            var root=GetAncestor(hwnd,2);if(root==IntPtr.Zero||root!=GetForegroundWindow())return false;
            if(GetWindowThreadProcessId(hwnd,out uint pid)!=GetCurrentThreadId()||pid!=(uint)Environment.ProcessId)return false;
            var name=ClassName(hwnd);var rootName=ClassName(root);
            // Renga Qt host, no WinForms/standard Edit/dialog classes. Qt may share HWNDs between widgets.
            return rootName.Contains("Qt",StringComparison.OrdinalIgnoreCase)&&!name.Contains("Edit",StringComparison.OrdinalIgnoreCase)&&!name.Contains("WindowsForms",StringComparison.OrdinalIgnoreCase)&&rootName!="#32770";
        }
        public void Dispose(){disabled=true;if(handle==IntPtr.Zero)return;if(!UnhookWindowsHookEx(handle)){Retained.Add(this);throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());}handle=IntPtr.Zero;}
        [StructLayout(LayoutKind.Sequential)]private struct NativeMessage{public IntPtr Hwnd;public uint Message;public UIntPtr WParam;public IntPtr LParam;public uint Time;public int X,Y;public uint Private;}
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]private delegate IntPtr HookProc(int code,IntPtr wParam,IntPtr lParam);
        [DllImport("user32.dll",SetLastError=true)]private static extern IntPtr SetWindowsHookExW(int id,HookProc proc,IntPtr module,uint thread);
        [DllImport("user32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool UnhookWindowsHookEx(IntPtr handle);
        [DllImport("user32.dll")]private static extern IntPtr CallNextHookEx(IntPtr hook,int code,IntPtr wParam,IntPtr lParam);
        [DllImport("user32.dll")]private static extern short GetKeyState(int key);
        [DllImport("user32.dll")]private static extern IntPtr GetFocus();
        [DllImport("user32.dll")]private static extern IntPtr GetAncestor(IntPtr hwnd,uint flags);
        [DllImport("user32.dll")]private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]private static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
        [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]private static extern int GetClassNameW(IntPtr hwnd,StringBuilder name,int max);
        [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool IsWindow(IntPtr hwnd);
        [DllImport("kernel32.dll")]private static extern uint GetCurrentThreadId();
    }
}
