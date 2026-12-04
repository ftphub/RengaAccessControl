using System.Diagnostics;
using System.Windows.Forms;
using IProject = Renga.IProject;
using IModel = Renga.IModel;

namespace RengaAccessControl;

public sealed partial class Plugin
{
    // COM stays on host UI/STA thread. Optional command observer never calls COM or blocks commands.
    private bool commandBusy;
    private System.Windows.Forms.Timer? guardTimer;
    private GuardRun? guard;
    private const int GuardInterval = 200;
    private sealed class GuardRun
    {
        public required Guid ModelId, ProjectId;
        public required Session State;
        public required Dictionary<Guid, Item> Initial;
        public required Dictionary<Guid, bool> BaselinePins;
        public required LabReport Report;
        public bool Automatic, Manual;
        public bool Advanced, FilterSelection;
        public int LongGaps, AdvancedPhase, SelectionEvents, SelectionRepairs, SelectionPolls, DeleteKeys, UndoKeys, RedoKeys, CommandMessages;
        public long SelectionEventStamp, LastSelectionPollStamp, LastTickStamp;
        public double MaxSelectionDelayMs;
        public DateTimeOffset SelectionPhaseStarted;
        public bool SelectionDirty;
        public Guid Own, Foreign, Extra;
        public int Phase, Repins, Releases, Breaches, Ticks, MaxTickMs;
        public int ForeignRepinsAtPhase;
        public DateTimeOffset Expiry, PhaseStarted, Deadline;
        public DateTimeOffset LastNotice = DateTimeOffset.MinValue;
        public DateTimeOffset LastTick;
        public double MaxGapMs;
        public readonly HashSet<Guid> SeenMissing = new();
        // Independent, object-specific record of denied disappearance observations.
        public readonly HashSet<Guid> DeniedMissing = new();
        public readonly Queue<DateTimeOffset> Repairs = new();
        public HashSet<Guid> PreviousSelection = new();
        public Dictionary<Guid, Item> Previous = new();
        public HashSet<Guid> PreviouslyRequired = new();
        public bool SawOwnRemoved, SawForeignPreserved, SawManualRepin;
        public bool Error, Finished;
        public readonly HashSet<Guid> GuardOwnedPins = new();
        public readonly Dictionary<Guid, AuditState> Audit = new();
        public readonly HashSet<Guid> AuditUnavailable = new();
        public int PlacementChanges, ParameterChanges;
        public Dictionary<Guid,Item>? BeforeCommittedBypass;
    }

    private bool GuardCommandAllowed(string name)
    {
        if(name is "Guard — состояние" or "Guard — остановить и сохранить отчёт" or "Открыть папку отчётов") return true;
        return guard?.Automatic!=true && (name is "RAC — проверка выделения" or "RAC — запрос доступа" or "RAC LAB — настройки" or "Selection Guard — включить/выключить" or "RAC — защищённое удаление LAB");
    }
    // Pin is one coarse protection bit: only full rights can release it. Never clear a pre-existing user pin.
    private static bool NeedPin(Policy p, Guid id, bool original, DateTimeOffset now) => original || !p.Can(id, Right.All, now);

    private void StartAssignedGuard()
    {
        var (p,m,s) = Context(); LocalOnly(app!);
        if (nativeProbeTimer != null || autoTestRunning || guard != null) throw new InvalidOperationException("Другой тест активен.");
        var initial = Snapshot(m);
        var assigned = initial.Values.Where(x => s.Policy.Sections.ContainsKey(x.Guid) && x.Type != Renga.EntityTypes.Level && x.Type != Renga.EntityTypes.UndefinedObject).ToList();
        if (assigned.Count == 0) throw new InvalidOperationException("Сначала назначьте объекты разделам АР/ВК.");
        if (initial.Count > 200) throw new InvalidOperationException("LAB ограничен 200 объектами. Используйте малую одноразовую копию.");
        if (!Confirm("Guard будет менять закрепление только явно назначенных объектов ("+assigned.Count+"). Работайте ТОЛЬКО на одноразовой локальной копии. Закройте её без сохранения. Запустить?")) return;
        StartGuard(p,m,s,initial,assigned.ToDictionary(x=>x.Guid,x=>x.Pinned),new LabReport(),false,false,Guid.Empty,Guid.Empty);
        Notify("Guard LAB включён", "Контроль назначенных объектов. Чужие объекты закрепляются. Не сохраняйте модель.");
    }

    private void GuardAutoTest() => PrepareGuard(true);
    private void GuardManualTest() => PrepareGuard(false);
    private void PrepareGuard(bool automatic, bool advanced=false)
    {
        if (guard != null || nativeProbeTimer != null || autoTestRunning) throw new InvalidOperationException("Другой тест активен.");
        var (p,m,s) = Context(); LocalOnly(app!);
        var before = Snapshot(m);
        if (before.Values.Any(x=>x.Type != Renga.EntityTypes.Level && x.Type != Renga.EntityTypes.UndefinedObject))
            throw new InvalidOperationException("Откройте новый пустой локальный проект; тест создаёт объекты.");
        var level = before.Values.FirstOrDefault(x=>x.Type==Renga.EntityTypes.Level) ?? throw new InvalidOperationException("Нет уровня.");
        if (!Confirm((automatic?"Автотест будет имитировать снятие закрепления, выдачу, отзыв и истечение прав через API.":"Будут созданы две колонны. После подготовки вручную снимите закрепление чужой, попробуйте Delete, Ctrl+Z и Ctrl+Y. Используйте меню остановки для отчёта.")+(advanced&&!automatic?"\nНаблюдатель UI считает только Delete, Ctrl+Z/Y и сообщения WM_COMMAND в текущем потоке Renga. Ввод не блокируется и не имитируется.":"")+"\n\nТолько пустой локальный проект. Закройте без сохранения.")) return;
        var r = new LabReport(); r.Info((advanced?"ADVANCED ":"GUARD ")+(automatic?"AUTO":"MANUAL")+": temporary committed objects; close without saving.");
        try
        {
            Guid own=Guid.Empty, foreign=Guid.Empty, extra=Guid.Empty;
            Transaction(p,()=>{
                var a=NewColumn(m,level.Id,0); var b=NewColumn(m,level.Id,3000);
                own=a.UniqueId; foreign=b.UniqueId;
                if (own==foreign || before.ContainsKey(own) || before.ContainsKey(foreign)) throw new InvalidOperationException("GUID тестовых объектов не уникальны.");
                a.Pinned=false; b.Pinned=false;
                if(automatic) { var c=NewColumn(m,level.Id,6000); extra=c.UniqueId; c.Pinned=false;
                    if(extra==own||extra==foreign||before.ContainsKey(extra)) throw new InvalidOperationException("GUID дополнительной колонны не уникален."); }
            });
            var initial=Snapshot(m);
            if (!initial.TryGetValue(own,out var aItem)||!initial.TryGetValue(foreign,out var bItem)||aItem.Pinned||bItem.Pinned||!initial.Keys.ToHashSet().SetEquals(automatic?before.Keys.Append(own).Append(foreign).Append(extra):before.Keys.Append(own).Append(foreign))) throw new InvalidOperationException("Подготовка колонн не подтверждена.");
            // Fresh LAB policy, scoped to this disposable project/session.
            s.Policy.Sections.Clear(); s.Policy.Grants.Clear(); s.Policy.Requests.Clear(); s.Policy.UserSection="АР";
            s.Policy.Sections[own]="АР"; s.Policy.Sections[foreign]="ВК";
            var pins=new Dictionary<Guid,bool>{{own,false},{foreign,false}};
            if(automatic){s.Policy.Sections[extra]="ВК"; pins[extra]=false;}
            r.Check("Созданы независимые колонны АР/ВК",true,$"own={own}; foreign={foreign}; extra={extra}");
            StartGuard(p,m,s,initial,pins,r,automatic,!automatic,own,foreign);
            guard!.Extra=extra;
            if(advanced) StartAdvanced(guard!);
            if (!automatic)
            {
                // Initial reconcile before selecting. No selection event handlers mutate selection.
                ReconcileGuard(guard!,p,m,DateTimeOffset.UtcNow);
                app!.Selection.SetSelectedObjects(new[]{bItem.Id});
                var selection=app.Selection.GetSelectedObjects().Cast<int>().ToHashSet();
                r.Check("Выделена колонна ВК для ручного теста",selection.SetEquals(new[]{bItem.Id}),"ID="+string.Join(",",selection));
                r.Info("Foreign selected initially; try native unpin, then select both for Delete.");
                Notify("Guard — ручной тест", "Снимите закрепление выделенной ВК. Затем выделите обе и нажмите Delete. Проверяйте Ctrl+Z/Y. Для отчёта — остановить Guard.");
            }
            else Notify("Guard — автотест", "Автоматические проверки запущены. Не меняйте модель и не переключайте вид до отчёта.");
        }
        catch(Exception ex)
        {
            r.Check("Подготовка Guard",false,ex.ToString());
            if (guard!=null) StopGuard("Ошибка подготовки"); else { Log("GUARD REPORT="+r.Save("Guard")); Notify("Guard — ошибка",ex.Message,true); }
        }
    }

    private void StartGuard(IProject p,IModel m,Session s,Dictionary<Guid,Item> initial,Dictionary<Guid,bool> pins,LabReport report,bool automatic,bool manual,Guid own,Guid foreign)
    {
        var now=DateTimeOffset.UtcNow;
        var g=new GuardRun{ModelId=m.Id,ProjectId=p.ProjectInfo.UniqueId,State=s,Initial=initial,BaselinePins=pins,Report=report,Automatic=automatic,Manual=manual,Own=own,Foreign=foreign,Previous=initial,PhaseStarted=now,Deadline=now.AddSeconds(automatic?30:180),LastTick=now,LastTickStamp=Stopwatch.GetTimestamp()};
        report.Info($"Renga={app!.VersionS}; project={g.ProjectId}; model={g.ModelId}; role={s.Policy.UserSection}; targets={pins.Count}; poll={GuardInterval}ms; mode=local-only");
        foreach(var x in pins) report.Info($"TARGET {x.Key} section={s.Policy.Section(x.Key)} originalPin={x.Value}");
        guard=g;
        guardTimer=new System.Windows.Forms.Timer{Interval=GuardInterval};
        guardTimer.Tick+=(_,_)=>GuardTick(); guardTimer.Start();
        Log("GUARD START "+g.ModelId);
    }

    private void GuardTick()
    {
        var g=guard;
        if(g==null||commandBusy) return;
        commandBusy=true;
        var sw=Stopwatch.StartNew();
        try
        {
            var now=DateTimeOffset.UtcNow;
            var stamp=Stopwatch.GetTimestamp();var gap=Stopwatch.GetElapsedTime(g.LastTickStamp,stamp).TotalMilliseconds;g.LastTickStamp=stamp;
            g.MaxGapMs=Math.Max(g.MaxGapMs,gap); g.LastTick=now; g.Ticks++;
            if(gap>500){g.LongGaps++;g.Report.Info($"UI GAP {gap:F0} ms; no continuous protection guarantee");}
            if(app==null||app.ConnectedToServer||app.ActiveView?.Type!=Renga.ViewType.ViewType_View3D||app.Project==null) { StopGuard("Контекст изменился: не локальный 3D-вид"); return; }
            var p=app.Project; var m=p.Model;
            if(m.Id!=g.ModelId||p.ProjectInfo.UniqueId!=g.ProjectId) { StopGuard("Проект или модель изменились"); return; }
            if(now>=g.Deadline) { if(g.Automatic) g.Report.Check("Автотест завершён в пределах лимита",false,"Timeout"); StopGuard("Лимит времени наблюдения"); return; }
            var current=ReconcileGuard(g,p,m,now);
            if(guard==g && g.Automatic) { if(g.Advanced&&g.AdvancedPhase<6) AdvanceAdvanced(g,p,m,current,now); else AdvanceGuardAuto(g,p,m,current,now); }
        }
        catch(Exception ex) { g.Error=true; g.Report.Check("Guard: ошибка наблюдения",false,ex.ToString()); StopGuard("Ошибка API — Guard остановлен"); }
        finally { g.MaxTickMs=Math.Max(g.MaxTickMs,(int)sw.ElapsedMilliseconds); commandBusy=false; }
    }

    private Dictionary<Guid,Item> ReconcileGuard(GuardRun g,IProject p,IModel m,DateTimeOffset now)
    {
        var current=Snapshot(m);
        if(current.Count>200) throw new InvalidOperationException("Превышен лимит LAB (200 объектов).");
        var policy=g.State.Policy;
        var required=g.BaselinePins.Where(x=>NeedPin(policy,x.Key,x.Value,now)).Select(x=>x.Key).ToHashSet();
        var missing=g.Previous.Keys.Except(current.Keys).ToArray();
        foreach(var id in missing)
        {
            if(!g.BaselinePins.ContainsKey(id)) { g.Report.Info("OTHER MISSING "+id); continue; }
            if(!g.SeenMissing.Add(id)) continue;
            bool denied=!policy.Can(id,Right.Delete,now);
            g.Report.Info($"MISSING {id} section={policy.Section(id)} deleteDeniedNow={denied}; selectedPreviously={g.PreviousSelection.Contains(id)}");
            if(denied) { g.DeniedMissing.Add(id); g.Breaches++; g.Report.Check("Чужой объект исчез — защита обойдена",false,id.ToString()); NoticeGuard(g,"Guard: нарушение","Чужой объект исчез. Автоматическое восстановление геометрии не выполняется.",true,now); }
            if(id==g.Own) g.SawOwnRemoved=true;
        }
        foreach(var id in current.Keys)
        {
            if(g.SeenMissing.Remove(id)) g.Report.Info($"REAPPEARED {id}; source unknown (e.g. Undo/Redo)");
        }
        if(missing.Contains(g.Own) && g.Foreign!=Guid.Empty && current.ContainsKey(g.Foreign)) g.SawForeignPreserved=true;
        // Observe native mixed deletion without claiming knowledge of the actual command.
        if(missing.Any(id=>g.BaselinePins.ContainsKey(id)&&policy.Can(id,Right.Delete,now)))
        {
            var blocked=g.PreviousSelection.Where(id=>required.Contains(id)&&current.ContainsKey(id)).ToArray();
            if(blocked.Length>0) { g.Report.Info("MIXED observation: allowed object disappeared; protected selected objects remain: "+string.Join(",",blocked)); NoticeGuard(g,"RAC — защищённые объекты",$"Сохранено защищённых объектов из предыдущего выделения: {blocked.Length}. Для изменений запросите права.",true,now,blocked,Right.Delete); }
        }
        var fixes=new List<(Item Item,bool Pin,bool Repair)>();
        foreach(var kv in g.BaselinePins)
        {
            if(!current.TryGetValue(kv.Key,out var item)) continue;
            bool need=required.Contains(kv.Key);
            if(need && !item.Pinned) fixes.Add((item,true,g.PreviouslyRequired.Contains(kv.Key)));
            // Only release pins that the Guard itself established under a previous restriction.
            else if(!need && item.Pinned && !kv.Value && g.GuardOwnedPins.Contains(kv.Key)) fixes.Add((item,false,false));
            else if(!need && !item.Pinned) g.GuardOwnedPins.Remove(kv.Key);
        }
        if(fixes.Count>0)
        {
            if(fixes.Any(f=>f.Repair))
            {
                while(g.Repairs.Count>0 && now-g.Repairs.Peek()>TimeSpan.FromSeconds(10)) g.Repairs.Dequeue();
                if(g.Repairs.Count>=8) throw new InvalidOperationException("Слишком частые восстановления: риск цикла Undo. Guard остановлен.");
                g.Repairs.Enqueue(now);
            }
            Transaction(p,()=>{ var c=m.GetObjects(); foreach(var f in fixes) { var o=c.GetById(f.Item.Id); if(o==null||o.UniqueId!=f.Item.Guid) throw new InvalidOperationException("Объект изменился до применения закрепления."); o.Pinned=f.Pin; } });
            current=Snapshot(m);
            foreach(var f in fixes)
            {
                if(!current.TryGetValue(f.Item.Guid,out var actual)||actual.Pinned!=f.Pin) throw new InvalidOperationException("Не подтверждено изменение закрепления "+f.Item.Guid);
                if(f.Pin) {g.Repins++; if(!g.BaselinePins[f.Item.Guid])g.GuardOwnedPins.Add(f.Item.Guid);}
                else {g.Releases++;g.GuardOwnedPins.Remove(f.Item.Guid);}
                g.Report.Info($"{(f.Pin?"PIN":"RELEASE")} {f.Item.Guid} repair={f.Repair} role={policy.UserSection}");
                if(f.Repair) { if(f.Item.Guid==g.Foreign) g.SawManualRepin=true; NoticeGuard(g,"Недостаточно прав", "Закрепление защищённого объекта восстановлено. Для редактирования, перемещения или удаления запросите права.",true,now,new[]{f.Item.Guid},Right.None); }
            }
        }
        g.PreviouslyRequired=required; g.Previous=current;
        if(g.Manual || g.Automatic) ObserveTestData(g,m,current,now);
        var selected=app!.Selection.GetSelectedObjects().Cast<int>().ToHashSet();
        g.PreviousSelection=current.Values.Where(x=>selected.Contains(x.Id)).Select(x=>x.Guid).ToHashSet();
        return current;
    }

    private void NoticeGuard(GuardRun g,string title,string text,bool warn,DateTimeOffset now,Guid[]? targets=null,Right rights=Right.All)
    {
        Log("GUARD "+title+" | "+text);
        if(g.Automatic || now-g.LastNotice<TimeSpan.FromSeconds(2)) return;
        g.LastNotice=now; Notify(title,text,warn,targets==null?null:()=>RequestFromGuard(g,targets,rights));
    }

    private static void SetTestPin(IProject p,IModel m,Item item,bool pin)
    {
        Transaction(p,()=>{var o=m.GetObjects().GetById(item.Id);if(o==null||o.UniqueId!=item.Guid)throw new InvalidOperationException("Не найден тестовый объект");o.Pinned=pin;});
    }
    private void AdvanceGuardAuto(GuardRun g,IProject p,IModel m,Dictionary<Guid,Item> current,DateTimeOffset now)
    {
        var r=g.Report; var policy=g.State.Policy;
        if(g.Phase==10)
        {
            r.Check("Guard обнаружил контролируемое удаление чужого объекта",g.DeniedMissing.Contains(g.Extra)&&!current.ContainsKey(g.Extra),"Проверка обнаружения по GUID, не предотвращения: "+g.Extra);
            var prior=g.BeforeCommittedBypass!;
            r.Check("При контрольном обходе нет посторонних удалений/изменения pins",current.Count==prior.Count-1&&prior.Where(x=>x.Key!=g.Extra).All(x=>current.TryGetValue(x.Key,out var item)&&item==x.Value));
            g.Finished=true; StopGuard("Автотест завершён"); return;
        }
        if(!current.TryGetValue(g.Own,out var own)||!current.TryGetValue(g.Foreign,out var foreign)||!current.TryGetValue(g.Extra,out var extra)) throw new InvalidOperationException("Автотест: тестовые объекты исчезли.");
        var key=(g.Foreign,"АР");
        switch(g.Phase)
        {
            case 0:
                r.Check("Guard: АР свободен, ВК закреплён",!own.Pinned&&foreign.Pinned&&extra.Pinned);
                g.ForeignRepinsAtPhase=g.Repins; SetTestPin(p,m,foreign,false);
                r.Check("Имитировано снятие закрепления через API",!Snapshot(m)[g.Foreign].Pinned);
                g.PhaseStarted=DateTimeOffset.UtcNow; g.Phase=1; break;
            case 1:
                r.Check("Guard восстановил снятое закрепление",foreign.Pinned&&g.Repins>g.ForeignRepinsAtPhase,$"elapsed ~{(DateTimeOffset.UtcNow-g.PhaseStarted).TotalMilliseconds:F0} ms (наблюдение после Apply, не гарантия задержки)");
                g.ForeignRepinsAtPhase=g.Repins;
                Transaction(p,()=>{ var c=m.GetObjects(); c.GetById(foreign.Id).Pinned=false; c.GetById(extra.Id).Pinned=false; });
                r.Check("Имитировано массовое снятие закрепления ВК",!Snapshot(m)[g.Foreign].Pinned&&!Snapshot(m)[g.Extra].Pinned);
                g.Phase=2; break;
            case 2:
                r.Check("Guard восстановил два закрепления",foreign.Pinned&&extra.Pinned&&g.Repins>=g.ForeignRepinsAtPhase+2);
                policy.Grants[key]=new Grant(Right.Move,now.AddMinutes(1)); g.Phase=3; break;
            case 3:
                r.Check("Move-only не снимает общую защиту",foreign.Pinned&&policy.Can(g.Foreign,Right.Move,now)&&!policy.Can(g.Foreign,Right.Delete,now)&&!policy.Can(g.Foreign,Right.Edit,now),"Штатное перемещение при частичном праве не реализовано.");
                policy.Grants[key]=new Grant(Right.All,now.AddMinutes(1)); g.Phase=4; break;
            case 4:
                r.Check("Полное разрешение снимает закрепление Guard",!foreign.Pinned&&policy.Can(g.Foreign,Right.All,now));
                policy.Grants.Remove(key); g.Phase=5; break;
            case 5:
                r.Check("Отзыв восстанавливает закрепление",foreign.Pinned&&!policy.Can(g.Foreign,Right.All,now));
                g.Expiry=now.AddSeconds(2); policy.Grants[key]=new Grant(Right.All,g.Expiry); g.Phase=6; break;
            case 6:
                r.Check("Временное полное разрешение снимает закрепление",!foreign.Pinned&&policy.Can(g.Foreign,Right.All,now)); g.Phase=7; break;
            case 7:
                if(now<g.Expiry) return;
                r.Check("Истечение разрешения возвращает защиту",foreign.Pinned&&!policy.Can(g.Foreign,Right.All,now));
                policy.UserSection="ВК"; g.Phase=8; break;
            case 8:
                r.Check("Переключение роли ВК меняет защиту",own.Pinned&&!foreign.Pinned&&!extra.Pinned);
                policy.UserSection="АР"; g.Phase=9; break;
            case 9:
                r.Check("Возврат роли АР меняет защиту",!own.Pinned&&foreign.Pinned&&extra.Pinned);
                r.Check("Свой объект свободен после возврата роли АР",!own.Pinned);
                r.Check("Состав модели не изменён Guard",current.Keys.ToHashSet().SetEquals(g.Initial.Keys));
                r.Check("Не изменены закрепления посторонних объектов",g.Initial.Where(x=>!g.BaselinePins.ContainsKey(x.Key)).All(x=>current.TryGetValue(x.Key,out var item)&&item.Pinned==x.Value.Pinned));
                r.Check("Исходное пользовательское закрепление не снимается (правило)",NeedPin(policy,g.Own,true,now));
                // Deliberate bypass in a single uncommitted operation; rollback protects the disposable model.
                var op=p.CreateOperation(); op.Start();
                try { m.GetObjects().GetById(foreign.Id).Pinned=false; m.DeleteObjectById(foreign.Id); bool gone=!Snapshot(m).ContainsKey(g.Foreign); r.Info("Unpin+Delete in one operation bypass="+gone); r.Info("Strict ACL from other API calls cannot be guaranteed; this is a bypass probe, not a protection pass."); }
                finally { op.Rollback(); }
                var after=Snapshot(m); bool rollbackOk=after.Count==current.Count&&current.All(x=>after.TryGetValue(x.Key,out var item)&&item==x.Value);
                r.Check("Rollback теста обхода: состав/ID/типы/pins",rollbackOk);
                if(!rollbackOk)throw new InvalidOperationException("Rollback не подтверждён: дальнейшие операции остановлены.");
                if(g.AuditUnavailable.Count==0&&g.Audit.Count==3)
                {
                    r.Check("Pinned исключён из аудита редактирования и присутствует в исходных метаданных",g.Audit.Values.All(a=>a.PinParameterPresent&&!a.Parameters.ContainsKey(AuditPinnedParameter)),"Закрепление проверяется отдельно в Pin Guard.");
                    r.Check("Наблюдаемые placement/параметры стабильны в ходе теста",g.PlacementChanges==0&&g.ParameterChanges==0,"Pinned исключён; не полное сравнение геометрии.");
                }
                else {r.Skip("Регрессия исключения Pinned", "Не все данные доступны.");r.Skip("Стабильность наблюдаемых данных", "Не все данные доступны.");}
                // Controlled committed deletion of ONLY the third disposable column tests detection by the real timer.
                g.BeforeCommittedBypass=after;
                g.DeniedMissing.Remove(g.Extra); // The next result must come from this controlled probe.
                Transaction(p,()=>{
                    var o=m.GetObjects().GetById(extra.Id);
                    if(o==null||o.UniqueId!=g.Extra)throw new InvalidOperationException("Не найден временный объект для контрольного обхода.");
                    o.Pinned=false; m.DeleteObjectById(extra.Id);
                    var changed=Snapshot(m);
                    if(changed.Count!=after.Count-1||!after.Where(x=>x.Key!=g.Extra).All(x=>changed.TryGetValue(x.Key,out var item)&&item==x.Value))throw new InvalidOperationException("Побочное изменение состава/pins в контрольном обходе; запрошен rollback.");
                });
                r.Info("Контрольный обход: третья временная колонна удалена через API одной операцией. Следующий опрос должен зарегистрировать нарушение; FAIL строгой защиты ожидаем.");
                g.Phase=10; break;
        }
    }
    private void GuardStatus()
    {
        var g=guard; if(g==null){Notify("Guard LAB", "Guard выключен.",true);return;}
        Notify("Guard LAB активен",$"Цели: {g.BaselinePins.Count}; опросов: {g.Ticks}; закреплений: {g.Repins}; снятий: {g.Releases}; обнаруженных нарушений: {g.Breaches}.",g.Breaches>0);
    }
    private void StopGuard(string reason,bool show=true)
    {
        guardTimer?.Stop(); guardTimer?.Dispose(); guardTimer=null;
        var g=guard; if(g==null)return;
        StopAdvanced(g); guard=null;
        try
        {
            g.Report.Info($"STOP {reason}; ticks={g.Ticks}; repins={g.Repins}; releases={g.Releases}; breaches={g.Breaches}; distinctDeniedMissing={g.DeniedMissing.Count}; maxTickMs={g.MaxTickMs}; maxGapMs={g.MaxGapMs:F0}; gapsOver500ms={g.LongGaps}; placementChanges={g.PlacementChanges}; parameterChanges={g.ParameterChanges}");
            if(g.Manual)
            {
                if(g.SawManualRepin) g.Report.Check("Наблюдалось снятие и восстановление закрепления ВК",true,"Источник изменения не идентифицирован.");
                else g.Report.Skip("Ручное снятие закрепления", "Не наблюдалось; отсутствие события не означает блокирование.");
                if(g.SawOwnRemoved) {g.Report.Check("Собственная колонна исчезла",true);g.Report.Check("ВК сохранена в момент наблюдения удаления АР",g.SawForeignPreserved);}
                else g.Report.Skip("Смешанное удаление", "Удаление АР не наблюдалось.");
            }
            if(g.Automatic&&!g.Finished)g.Report.Skip("Оставшиеся шаги автотеста", "Остановлено до завершения; phase="+g.Phase+"; advancedPhase="+g.AdvancedPhase);
            g.Report.Skip("Строгий запрет Unpin/Delete до выполнения", "Guard восстанавливает состояние после обнаружения. Есть окно обхода.");
            g.Report.Skip("Гарантия штатного изменения параметров/перемещения и Undo/Redo", "Guard наблюдает ограниченный набор данных тестовых колонн, не перехватывает команды и не сравнивает всю геометрию.");
            g.Report.Skip("Синхронизация двух клиентов", "Только локальная модель.");
            g.Report.Info("Pins not reverted on stop; discard disposable model without saving. No automatic geometry restore.");
            string path=g.Report.Save(g.Advanced?(g.Automatic?"Advanced-Auto":"Advanced-Manual"):(g.Automatic?"Guard-Auto":"Guard-Manual")); Log("GUARD REPORT="+path);
            if(show)Notify("Guard остановлен",$"{reason}. PASS {g.Report.Passed} / FAIL {g.Report.Failed} / SKIP {g.Report.Skipped}. Отчёт в Reports. Закройте без сохранения.",g.Report.Failed>0);
        }
        catch(Exception ex){Log("GUARD REPORT ERROR "+ex);if(show)Notify("Guard — ошибка отчёта",ex.Message,true);}
    }
}
