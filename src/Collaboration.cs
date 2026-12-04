using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using IProject = Renga.IProject;
using IModel = Renga.IModel;

namespace RengaAccessControl;

public sealed partial class Plugin
{
    // Observer only: never calls Publish, Synchronize, SetSelectedObjects or any model mutation.
    // All COM reads on the host UI thread. Callbacks enqueue managed event values only.
    private CollaborationRun? collaboration;
    private System.Windows.Forms.Timer? collaborationTimer;
    private static readonly JsonSerializerOptions CollabJson = new() { WriteIndented = true };
    private const int CollabMaxObjects=200, CollabMaxEvents=5000;
    private sealed record CollabEvent(string Name, string Utc, string Result, int? Code);
    private sealed record CollabPoint(int Stage, string Utc, bool Connected, bool Present, bool? Pinned,
        string? Placement, string? ParameterHash, int SyncEvents, int SyncOk, int Count);
    private sealed record CollabData(string Version, string RunId, string Side, Guid ProjectId, Guid ModelId,
        Guid TargetId, string ConfiguredUserHash, bool? Realtime, string RengaVersion,
        bool ProjectEvents, bool AppEvents, string StopReason, int DroppedEvents, CollabPoint[] Points);
    private sealed class CollaborationRun
    {
        public required Guid ProjectId, ModelId, TargetId;
        public required string Side, RunId, RengaVersion;
        public string UserHash="unknown";
        public bool? Realtime;
        public bool Connected, HasProjectEvents, HasAppEvents, Closing;
        public readonly LabReport Report=new();
        public readonly ConcurrentQueue<CollabEvent> Events=new();
        public readonly List<CollabPoint> Points=new();
        public readonly List<string> Timeline=new();
        public readonly List<(object Source, EventInfo Event, Delegate Handler)> Subscriptions=new();
        public object? ProjectSource, AppSource;
        public Dictionary<Guid,Item> Previous=new();
        public string? Placement, ParameterHash;
        public int SyncEvents, SyncOk, SyncFailed, SyncUnknown, Pending, Dropped, Polls, ReadErrors;
        public long LastPoll=Stopwatch.GetTimestamp();
        public double MaxGap;
        public DateTimeOffset Deadline=DateTimeOffset.UtcNow.AddMinutes(25);
    }
    private bool CollaborationCommandAllowed(string n) => n is "Collaboration — контрольная точка" or "Collaboration — состояние" or "Collaboration — завершить и создать ZIP" or "Открыть папку отчётов";
    private void StartCollaboration()
    {
        if(collaboration!=null||guard!=null||nativeProbeTimer!=null||autoTestRunning)throw new InvalidOperationException("Другой тест активен.");
        var(p,m,s)=Context();
        if(!app!.ConnectedToServer)throw new InvalidOperationException("Подключитесь к серверу и откройте опубликованный одноразовый проект.");
        var initial=Snapshot(m);
        if(initial.Count>CollabMaxObjects)throw new InvalidOperationException("Диагностика ограничена 200 объектами. Используйте отдельный тестовый проект.");
        var selected=Selected(m);
        if(selected.Count!=1||selected[0].Type!=Renga.EntityTypes.Column)throw new InvalidOperationException("Выделите одну тестовую колонну, одинаковую на обоих клиентах.");
        if(selected[0].Pinned)throw new InvalidOperationException("Начальное состояние тестовой колонны должно быть без закрепления.");
        var projectId=p.ProjectInfo.UniqueId;var modelId=m.Id;var target=selected[0].Guid;
        var answer=MessageBox.Show("Одноразовый опубликованный проект?\n\nДа — клиент A (АР), выполняет Pin и Unpin.\nНет — клиент B (ВК), наблюдает и затем перемещает колонну.\nОтмена — выйти.\n\nRAC не меняет модель и не синхронизирует её. Синхронизация F5 выполняется вами; изменения попадут на сервер. Не используйте рабочий проект.","RAC Collaboration LAB",MessageBoxButtons.YesNoCancel,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button3);
        if(answer==DialogResult.Cancel)return;
        var(p2,m2,_)=Context();
        if(!app.ConnectedToServer||p2.ProjectInfo.UniqueId!=projectId||m2.Id!=modelId)throw new InvalidOperationException("Контекст изменился.");
        initial=Snapshot(m2);
        if(initial.Count>CollabMaxObjects||!initial.TryGetValue(target,out var item)||item.Pinned||item.Type!=Renga.EntityTypes.Column)throw new InvalidOperationException("Исходный объект или состав модели изменился.");
        var g=new CollaborationRun{ProjectId=projectId,ModelId=modelId,TargetId=target,Side=answer==DialogResult.Yes?"A":"B",RunId=Guid.NewGuid().ToString("N"),RengaVersion=app.VersionS,Connected=true,Previous=initial};
        collaboration=g;
        try
        {
            g.Report.Info($"COLLAB READ ONLY; side={g.Side}; run={g.RunId}; project={projectId}; model={modelId}; target={target}; Renga={g.RengaVersion}; count={initial.Count}; utc={DateTimeOffset.UtcNow:O}");
            try
            {
                var settings=app.CollaborationSettings;
                string user=settings.UserName??"";
                // Hash only: avoid collecting raw user name, host, or access key. Not authenticated identity.
                g.UserHash=string.IsNullOrWhiteSpace(user)?"empty":Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user))).Substring(0,16);
                g.Realtime=settings.RealtimeCollaboration;
                g.Report.Info($"Configured user hash={g.UserHash}; realtime={g.Realtime}; not authenticated identity; no host/key recorded");
            }
            catch(Exception ex){g.Report.Skip("Настройки совместной работы",ex.GetType().Name);}
            // App close event is required for safe lifetime of the project event wrapper.
            try
            {
                g.AppSource=CreateEventSource("ApplicationEventSource",app);
                BindCollab(g,g.AppSource,"BeforeProjectClose",_=>OnCollabClosing(g));
                BindCollab(g,g.AppSource,"BeforeApplicationClose",_=>OnCollabClosing(g));
                g.HasAppEvents=true;
                BindCollab(g,g.AppSource,"ConnectedToServer",args=>QueueCollab(g,"ConnectedToServer",args));
                BindCollab(g,g.AppSource,"DisconnectedFromServer",args=>QueueCollab(g,"DisconnectedFromServer",args));
                g.Report.Check("Подписка на события приложения",true);
            }
            catch(Exception ex){g.Report.Skip("Подписка на события приложения",ex.GetType().Name+": "+ex.Message);}
            if(g.HasAppEvents)
            {
                try
                {
                    g.ProjectSource=CreateEventSource("ProjectCollaborationEventSource",p2);
                    BindCollab(g,g.ProjectSource,"ProjectSynchronized",args=>QueueCollab(g,"ProjectSynchronized",args));
                    g.HasProjectEvents=true;
                    try{BindCollab(g,g.ProjectSource,"ProjectPublished",args=>QueueCollab(g,"ProjectPublished",args));}catch(Exception ex){g.Report.Skip("Событие публикации",ex.GetType().Name);}
                    g.Report.Check("Подписка на события синхронизации",true);
                }
                catch(Exception ex){ReleaseCollabSource(g,true);g.Report.Skip("Подписка на синхронизацию",ex.GetType().Name+": "+ex.Message);}
            }
            else g.Report.Skip("Подписка на синхронизацию","Нет подтверждённого обработчика закрытия проекта; остаётся опрос.");
            ReadCollabTarget(g,m2,initial);
            g.Points.Add(MakeCollabPoint(g,0));
            g.Report.Check("Исходная колонна доступна и не закреплена",true,target.ToString());
            if(g.Placement==null)g.Report.Skip("Исходное положение","Не удалось прочитать ILevelObject/параметры.");
            CollabLine(g,"BASELINE",$"pin={item.Pinned}; objects={initial.Count}");
            collaborationTimer=new System.Windows.Forms.Timer{Interval=500};
            collaborationTimer.Tick+=(_,_)=>CollaborationTick(g);collaborationTimer.Start();
            Notify("Collaboration LAB — клиент "+g.Side,"Наблюдение начато. Выполните сценарий A/B из README. Контрольная точка 0 записана.");
        }
        catch(Exception ex){g.Report.Check("Запуск наблюдения",false,ex.ToString());StopCollaboration("Ошибка запуска");}
    }
    // Utility assembly is supplied with SDK. Reflect event delegate signatures to tolerate wrapper variations.
    private static object CreateEventSource(string name,object com)
    {
        var type=typeof(Renga.ActionEventSource).Assembly.GetTypes().Single(t=>t.Name==name);
        var ctor=type.GetConstructors().Single(c=>c.GetParameters().Length==1);
        return ctor.Invoke(new[]{com});
    }
    private static void BindCollab(CollaborationRun g,object source,string name,Action<object?[]> callback)
    {
        var ev=source.GetType().GetEvent(name)??throw new MissingMemberException(source.GetType().FullName,name);
        var type=ev.EventHandlerType??throw new InvalidOperationException("No event delegate");
        var invoke=type.GetMethod("Invoke")!;
        if(invoke.ReturnType!=typeof(void)||invoke.GetParameters().Any(p=>p.ParameterType.IsByRef))throw new NotSupportedException("Unsupported event signature");
        var args=invoke.GetParameters().Select(p=>Expression.Parameter(p.ParameterType,p.Name)).ToArray();
        var array=Expression.NewArrayInit(typeof(object),args.Select(a=>Expression.Convert(a,typeof(object))));
        var handler=Expression.Lambda(type,Expression.Invoke(Expression.Constant(callback),array),args).Compile();
        ev.AddEventHandler(source,handler);g.Subscriptions.Add((source,ev,handler));
    }
    private static void QueueCollab(CollaborationRun g,string name,object?[] args)
    {
        // Never access COM or call Renga from event callback.
        try
        {
            if(System.Threading.Interlocked.Increment(ref g.Pending)>CollabMaxEvents){System.Threading.Interlocked.Decrement(ref g.Pending);System.Threading.Interlocked.Increment(ref g.Dropped);return;}
            int? code=null;string value="unknown";
            foreach(var arg in args)
            {
                if(arg==null)continue;
                if(arg.GetType().IsEnum){code=Convert.ToInt32(arg);value=arg.ToString()??"enum";break;}
                if(arg is int n){code=n;value=n.ToString();break;}
                // Managed EventArgs wrapper may expose the result; never inspect a COM RCW.
                if(arg is EventArgs && !System.Runtime.InteropServices.Marshal.IsComObject(arg))
                {
                    foreach(var prop in arg.GetType().GetProperties().Where(x=>x.GetIndexParameters().Length==0 && (x.Name=="Result"||x.Name=="SynchronizeResult"||x.Name=="PublishResult")))
                    {
                        if(!prop.PropertyType.IsEnum&&prop.PropertyType!=typeof(int))continue;
                        var v=prop.GetValue(arg);if(v!=null){code=Convert.ToInt32(v);value=v.ToString()??"unknown";break;}
                    }
                }
                if(code.HasValue)break;
            }
            g.Events.Enqueue(new(name,DateTimeOffset.UtcNow.ToString("O"),value,code));
        }
        catch{System.Threading.Interlocked.Decrement(ref g.Pending);System.Threading.Interlocked.Increment(ref g.Dropped);}
    }
    private void OnCollabClosing(CollaborationRun g)
    {
        // Renga requires project event source disposal before the project becomes invalid.
        // Do not read the model or write reports in this callback.
        g.Closing=true;ReleaseCollabSource(g,true);
    }
    private static void ReleaseCollabSource(CollaborationRun g,bool project)
    {
        var source=project?g.ProjectSource:g.AppSource;
        if(source==null)return;
        foreach(var sub in g.Subscriptions.Where(x=>ReferenceEquals(x.Source,source)).ToArray())
        {
            try{sub.Event.RemoveEventHandler(sub.Source,sub.Handler);}catch{}
            g.Subscriptions.Remove(sub);
        }
        try{if(source is IDisposable d)d.Dispose();}catch{}
        if(project)g.ProjectSource=null;else g.AppSource=null;
    }
    private static void CollabLine(CollaborationRun g,string kind,string detail)
    {
        var text=$"{DateTimeOffset.UtcNow:O}\t{kind}\t{detail}";
        if(g.Timeline.Count<CollabMaxEvents)g.Timeline.Add(text);else g.Dropped++;
    }
    private static void DrainCollabEvents(CollaborationRun g)
    {
        while(g.Events.TryDequeue(out var e))
        {
            System.Threading.Interlocked.Decrement(ref g.Pending);
            CollabLine(g,e.Name,$"eventUtc={e.Utc}; result={e.Result}; code={e.Code?.ToString()??"unknown"}");
            if(e.Name=="ProjectSynchronized")
            {
                g.SyncEvents++;
                if(e.Code==0)g.SyncOk++;else if(e.Code.HasValue)g.SyncFailed++;else g.SyncUnknown++;
            }
        }
    }
    private static string HashParameters(AuditState state)
    {
        var normalized=JsonSerializer.Serialize(state.Parameters.OrderBy(x=>x.Key).Select(x=>new{ id=x.Key,value=x.Value }));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
    private static void ReadCollabTarget(CollaborationRun g,IModel model,Dictionary<Guid,Item> current)
    {
        string? placement=null,hash=null;
        if(current.TryGetValue(g.TargetId,out var item))
        {
            try{var a=ReadColumnAudit(model.GetObjects().GetById(item.Id));// Normalize the local level ID to a stable GUID; retain a raw scalar hash only for same-client observation.
                var obj=model.GetObjects().GetById(item.Id);
                var level=obj as Renga.ILevelObject;
                if(level!=null){var levelObj=model.GetObjects().GetById(level.LevelId);var sep=a.Placement.IndexOf(';');placement=levelObj!=null&&sep>=0?"levelGuid="+levelObj.UniqueId+a.Placement[sep..]:null;}
                hash=HashParameters(a);}
            catch(Exception ex){g.ReadErrors++;if(g.ReadErrors<=3)CollabLine(g,"TARGET AUDIT ERROR",ex.GetType().Name);}
        }
        if(g.Placement!=placement)CollabLine(g,"PLACEMENT",$"before={g.Placement??"unknown"}; after={placement??"unknown"}; source unknown");
        if(g.ParameterHash!=hash)CollabLine(g,"PARAMETERS HASH",$"before={g.ParameterHash??"unknown"}; after={hash??"unknown"}; source unknown");
        g.Placement=placement;g.ParameterHash=hash;
    }
    private void SampleCollab(CollaborationRun g)
    {
        DrainCollabEvents(g);
        if(g.Closing||app==null)throw new InvalidOperationException("Проект закрывается.");
        bool connected=app.ConnectedToServer;
        if(connected!=g.Connected){g.Connected=connected;CollabLine(g,"CONNECTION",connected.ToString());}
        var p=app.Project??throw new InvalidOperationException("Проект закрыт.");var m=p.Model;
        if(p.ProjectInfo.UniqueId!=g.ProjectId||m.Id!=g.ModelId)throw new InvalidOperationException("Контекст проекта изменился.");
        var current=Snapshot(m);
        if(current.Count>CollabMaxObjects)throw new InvalidOperationException("Превышен лимит 200 объектов.");
        foreach(var id in current.Keys.Except(g.Previous.Keys))CollabLine(g,"ADDED",id.ToString());
        foreach(var id in g.Previous.Keys.Except(current.Keys))CollabLine(g,"MISSING",id.ToString());
        foreach(var id in current.Keys.Intersect(g.Previous.Keys))
        {
            var a=g.Previous[id];var b=current[id];
            if(a.Pinned!=b.Pinned)CollabLine(g,"PIN CHANGED",$"{id} {a.Pinned}->{b.Pinned}; source unknown");
            if(a.Type!=b.Type)CollabLine(g,"TYPE CHANGED",$"{id} {a.Type}->{b.Type}");
        }
        ReadCollabTarget(g,m,current);g.Previous=current;g.Polls++;
    }
    private void CollaborationTick(CollaborationRun g)
    {
        if(collaboration!=g||commandBusy)return;
        commandBusy=true;
        try
        {
            if(g.Closing){StopCollaboration("Закрытие проекта");return;}
            if(DateTimeOffset.UtcNow>=g.Deadline){StopCollaboration("Лимит наблюдения 25 минут");return;}
            double gap=Stopwatch.GetElapsedTime(g.LastPoll).TotalMilliseconds;g.LastPoll=Stopwatch.GetTimestamp();g.MaxGap=Math.Max(g.MaxGap,gap);
            if(gap>1500)CollabLine(g,"UI GAP",$"{gap:F0} ms; events may be delayed");
            SampleCollab(g);
        }
        catch(Exception ex){g.Report.Skip("Продолжение наблюдения",ex.Message);StopCollaboration("Контекст изменился или ошибка чтения");}
        finally{commandBusy=false;}
    }
    private static CollabPoint MakeCollabPoint(CollaborationRun g,int stage)
    {
        bool present=g.Previous.TryGetValue(g.TargetId,out var item);
        return new(stage,DateTimeOffset.UtcNow.ToString("O"),g.Connected,present,present?item!.Pinned:null,g.Placement,g.ParameterHash,g.SyncEvents,g.SyncOk,g.Previous.Count);
    }
    private void CollaborationCheckpoint()
    {
        var g=collaboration??throw new InvalidOperationException("Наблюдение не запущено.");
        int stage=g.Points.Count;if(stage>3)throw new InvalidOperationException("Все контрольные точки записаны. Завершите и создайте ZIP.");
        string[] labels={"Исходное состояние","После закрепления A и синхронизации обоих","После снятия закрепления A и синхронизации обоих","После перемещения B и синхронизации обоих"};
        if(MessageBox.Show($"Точка {stage}: {labels[stage]}\n\nЗаписать фактическое состояние? Даже если ожидаемое изменение не пришло, зафиксируйте результат.","RAC Collaboration",MessageBoxButtons.OKCancel,MessageBoxIcon.Information)!=DialogResult.OK)return;
        if(g.Closing)throw new InvalidOperationException("Проект закрывается.");
        SampleCollab(g);var point=MakeCollabPoint(g,stage);g.Points.Add(point);
        g.Report.Info($"CHECKPOINT {stage}; connected={point.Connected}; present={point.Present}; pin={point.Pinned}; syncEvents={point.SyncEvents}; syncOK={point.SyncOk}; placement={point.Placement??"unknown"}");
        CollabLine(g,"CHECKPOINT",$"{stage}; pin={point.Pinned}; syncOK={point.SyncOk}");
        Notify("Контрольная точка "+stage,$"Клиент {g.Side}. Pin: {point.Pinned?.ToString()??"нет объекта"}. Синхронизации OK: {point.SyncOk}. Следующий этап по README.");
    }
    private void CollaborationStatus()
    {
        var g=collaboration??throw new InvalidOperationException("Наблюдение не запущено.");
        SampleCollab(g);var point=MakeCollabPoint(g,-1);
        Notify("Collaboration — "+g.Side,$"Точек: {g.Points.Count}/4; Sync OK: {g.SyncOk}; pin: {point.Pinned?.ToString()??"нет объекта"}; подключение: {g.Connected}.");
    }
    private void StopCollaboration(string reason,bool show=true)
    {
        var g=collaboration;if(g==null)return;collaboration=null;
        collaborationTimer?.Stop();collaborationTimer?.Dispose();collaborationTimer=null;
        ReleaseCollabSource(g,true);ReleaseCollabSource(g,false);DrainCollabEvents(g);
        try
        {
            g.Report.Info($"STOP {reason}; polls={g.Polls}; syncEvents={g.SyncEvents}; ok={g.SyncOk}; failed={g.SyncFailed}; unknown={g.SyncUnknown}; maxGapMs={g.MaxGap:F0}; auditErrors={g.ReadErrors}; dropped={g.Dropped}");
            if(g.SyncEvents>0)g.Report.Check("События синхронизации получены",true,g.SyncEvents.ToString());else g.Report.Skip("События синхронизации","Не наблюдались.");
            if(g.SyncOk>0)g.Report.Check("Результат успешной синхронизации наблюдался",true,g.SyncOk.ToString());else g.Report.Skip("Успешная синхронизация","Нет подтверждённого кода OK.");
            if(g.Points.Count==4)g.Report.Check("Четыре контрольные точки записаны",true);else g.Report.Skip("Все контрольные точки","Получено "+g.Points.Count+"/4.");
            g.Report.Skip("Распространение закрепления и изменений","Сравните два независимых ZIP A/B. Наблюдение одного клиента не доказывает источник.");
            g.Report.Skip("Строгая ACL / предотвращение конфликтов","Наблюдение не блокирует команды и не меняет модель.");
            var path=g.Report.Save("Collaboration-"+g.Side);
            var data=new CollabData("0.0.6",g.RunId,g.Side,g.ProjectId,g.ModelId,g.TargetId,g.UserHash,g.Realtime,g.RengaVersion,g.HasProjectEvents,g.HasAppEvents,reason,g.Dropped,g.Points.ToArray());
            string zip=Path.Combine(ReportDir,$"RAC-Collaboration-{g.Side}-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{g.RunId[..8]}.zip");
            using(var z=ZipFile.Open(zip,ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(path,"report.txt");WriteZip(z,"session.json",JsonSerializer.Serialize(data,CollabJson));
                WriteZip(z,"timeline.tsv","utc\tevent\tdetail\r\n"+string.Join("\r\n",g.Timeline));
                WriteZip(z,"README.txt","RAC 0.0.6 LAB. Read-only observer. Level GUID normalized; scalar hash is local-only (may contain local IDs). Configured user hash is not authentication. No credentials or model file. UTC timestamps. Use both A and B ZIP for comparison.");
            }
            Log("COLLAB ZIP="+zip);
            if(show)Notify("Collaboration завершён",$"Клиент {g.Side}. ZIP сохранён в Reports. Пришлите архивы A и B.",g.SyncFailed>0);
        }
        catch(Exception ex){Log("COLLAB SAVE ERROR "+ex);if(show)Notify("Collaboration — ошибка отчёта",ex.Message,true);}
    }
    private static void WriteZip(ZipArchive z,string name,string text)
    {
        using var w=new StreamWriter(z.CreateEntry(name,CompressionLevel.Optimal).Open(),new UTF8Encoding(true));w.Write(text);
    }
    private static CollabData ReadCollabZip(string path)
    {
        using var z=ZipFile.OpenRead(path);var e=z.GetEntry("session.json")??throw new InvalidDataException("Нет session.json.");
        if(e.Length>100_000)throw new InvalidDataException("Слишком большой session.json.");
        using var reader=new StreamReader(e.Open());var data=JsonSerializer.Deserialize<CollabData>(reader.ReadToEnd(),CollabJson)??throw new InvalidDataException("Неверные данные.");
        if(data.Version is not ("0.0.5" or "0.0.6")||data.Side is not ("A" or "B")||data.Points==null||data.Points.Length>4||!data.Points.Select(x=>x.Stage).SequenceEqual(Enumerable.Range(0,data.Points.Length)))throw new InvalidDataException("Неверная версия или контрольные точки.");
        return data;
    }
    private void CompareCollaborationBundles()
    {
        using var dialog=new OpenFileDialog{Title="Выберите два архива Collaboration A и B",Filter="ZIP (*.zip)|*.zip",Multiselect=true,InitialDirectory=ReportDir};
        if(dialog.ShowDialog()!=DialogResult.OK)return;
        if(dialog.FileNames.Length!=2)throw new InvalidOperationException("Выберите ровно два ZIP.");
        var a=ReadCollabZip(dialog.FileNames[0]);var b=ReadCollabZip(dialog.FileNames[1]);
        if(a.Side=="B")(a,b)=(b,a);
        if(a.Side!="A"||b.Side!="B"||a.RunId==b.RunId||a.ProjectId!=b.ProjectId||a.ModelId!=b.ModelId||a.TargetId!=b.TargetId)throw new InvalidOperationException("Нужны разные A/B сеансы одного проекта, модели и GUID колонны.");
        var report=new LabReport();report.Info($"COMPARE A={a.RunId}; B={b.RunId}; project={a.ProjectId}; target={a.TargetId}; realtime A={a.Realtime} B={b.Realtime}; same configured hash={a.ConfiguredUserHash==b.ConfiguredUserHash}");
        report.Check("Совпали проект, модель и GUID",true);
        if(a.ConfiguredUserHash is "unknown" or "empty"||b.ConfiguredUserHash is "unknown" or "empty")report.Skip("Различие настроенных имён","Не удалось определить.");else report.Check("Различные настроенные имена (не аутентификация)",a.ConfiguredUserHash!=b.ConfiguredUserHash);
        bool baseline=a.Points.Length>0&&b.Points.Length>0&&a.Points[0].Connected&&b.Points[0].Connected&&a.Points[0].Present&&b.Points[0].Present&&a.Points[0].Pinned==false&&b.Points[0].Pinned==false;
        report.Check("Исходное состояние: оба видят незакреплённую колонну",baseline);
        bool ready(int stage)=>baseline&&a.Points.Length>stage&&b.Points.Length>stage&&a.Points[stage].Connected&&b.Points[stage].Connected&&a.Points[stage].Present&&b.Points[stage].Present&&a.Points[stage].SyncOk>a.Points[stage-1].SyncOk&&b.Points[stage].SyncOk>b.Points[stage-1].SyncOk&&a.DroppedEvents==0&&b.DroppedEvents==0;
        for(int stage=1;stage<=2;stage++)
        {
            bool expected=stage==1;string label=stage==1?"Закрепление":"Снятие закрепления";
            if(!ready(stage)){report.Skip(label,"Нет полных контрольных точек и успешной синхронизации обоих после предыдущей точки.");continue;}
            var ap=a.Points[stage];var bp=b.Points[stage];
            if(ap.Pinned!=expected || (stage==2&&a.Points[1].Pinned!=true)){report.Skip(label,"Клиент A не подтвердил заданное исходное действие.");continue;}
            if(stage==2&&b.Points[1].Pinned!=true){report.Skip(label,"На B не подтверждено предшествующее закрепление; снятие нельзя доказать.");continue;}
            report.Info($"OBSERVE {label}: A={ap.Pinned}; B={bp.Pinned}; matching={ap.Pinned==bp.Pinned}");
            // PASS means matching observed states, not that locking is safe for ACL.
            report.Check(label+": состояние совпало на A/B",ap.Pinned==bp.Pinned,"Если совпало, состояние могло распространиться; исключите другие действия.");
            if(expected&&bp.Pinned==true)report.Info("CONFLICT RISK: B видит закреплённый объект; активный Pin Guard на сервере потенциально мешает владельцу.");
        }
        if(!ready(3)||a.Points[2].Placement==null||b.Points[2].Placement==null||a.Points[3].Placement==null||b.Points[3].Placement==null)report.Skip("Перемещение B → A","Нет подтверждённых синхронизаций или положения.");
        else if(b.Points[2].Placement==b.Points[3].Placement)report.Skip("Перемещение B → A","На B не зафиксировано изменение положения.");
        else
        {
            // Level numeric IDs may differ across clients; compare coordinates/axes/offset after first semicolon.
            static string coords(string value)=>value.Contains(';')?value[(value.IndexOf(';')+1)..]:value;
            bool levelMatch=a.Version!="0.0.6"||b.Version!="0.0.6"||a.Points[3].Placement!.Split(';')[0]==b.Points[3].Placement!.Split(';')[0];
            bool match=levelMatch&&coords(a.Points[3].Placement!)==coords(b.Points[3].Placement!)&&coords(a.Points[2].Placement!)!=coords(a.Points[3].Placement!);
            report.Check("Перемещение B наблюдалось на A",match,"Сравнение координат, осей, offset; не полная геометрия.");
        }
        report.Skip("Строгая ACL","Сравнение состояния двух клиентов не проверяет предотвращение операций.");
        string result=report.Save("Collaboration-Compare");Notify("Сравнение A/B",$"PASS {report.Passed} / FAIL {report.Failed} / SKIP {report.Skipped}. Отчёт в Reports.",report.Failed>0);
    }
    private void BundleRecentReports()
    {
        Directory.CreateDirectory(ReportDir);
        var files=new DirectoryInfo(ReportDir).GetFiles("RAC-*.txt").Where(x=>x.Length<=5_000_000).OrderByDescending(x=>x.LastWriteTimeUtc).Take(20).ToArray();
        if(files.Length==0)throw new InvalidOperationException("Нет отчётов для архива.");
        if(!Confirm($"Упаковать последние {files.Length} TXT-отчётов RAC? Они могут содержать GUID, параметры и сведения о тестовой модели. Проверьте архив перед отправкой. Общий журнал и модель не включаются."))return;
        string path=Path.Combine(ReportDir,$"RAC-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss-fff}.zip");
        using(var z=ZipFile.Open(path,ZipArchiveMode.Create))foreach(var f in files)z.CreateEntryFromFile(f.FullName,f.Name);
        Notify("Диагностический архив",Path.GetFileName(path)+" сохранён в Reports.");
    }
}
