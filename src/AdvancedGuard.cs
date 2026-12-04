using System.Diagnostics;
using System.Runtime.InteropServices;
using IModel = Renga.IModel;

namespace RengaAccessControl;

public sealed partial class Plugin
{
    private Renga.SelectionEventSource? advancedSelection;
    private System.Windows.Forms.Timer? selectionTimer;
    private CommandObserver? commandObserver;
    private void AdvancedAutoTest()=>PrepareGuard(true,true);
    private void AdvancedManualTest()=>PrepareGuard(false,true);

    private void StartAdvanced(GuardRun g)
    {
        g.Advanced=true;
        g.Report.Info("Advanced: deferred selection observer; filtering OFF by default. Local diagnostic only.");
        g.SelectionEventStamp=Stopwatch.GetTimestamp();
        try
        {
            advancedSelection=new Renga.SelectionEventSource(app!.Selection);
            advancedSelection.ModelSelectionChanged+=(_,_)=>{
                // No COM, no model changes, no selection changes inside event handler.
                System.Threading.Interlocked.Increment(ref g.SelectionEvents);
                System.Threading.Interlocked.Exchange(ref g.SelectionEventStamp,Stopwatch.GetTimestamp());
                System.Threading.Volatile.Write(ref g.SelectionDirty,true);
            };
            g.Report.Check("Подписка на событие выделения",true);
        }
        catch(Exception ex){g.Report.Skip("Подписка на событие выделения",ex.Message);}
        selectionTimer=new System.Windows.Forms.Timer{Interval=40};
        selectionTimer.Tick+=(_,_)=>SelectionTick(g);
        selectionTimer.Start();
        if(g.Manual)
        {
            try{commandObserver=new CommandObserver(g);g.Report.Check("Локальный наблюдатель сообщений UI установлен",true,"WH_GETMESSAGE, current thread, read-only");}
            catch(Exception ex){g.Report.Skip("Наблюдатель сообщений UI",ex.Message);}
        }
        else g.Report.Skip("Штатные клавиши", "Нет эмуляции ввода; проверяются отдельно в ручном режиме.");
    }
    private void SelectionTick(GuardRun g)
    {
        if(guard!=g||commandBusy)return;
        bool pending=System.Threading.Volatile.Read(ref g.SelectionDirty);
        if(!pending&&(!g.FilterSelection||Stopwatch.GetElapsedTime(g.LastSelectionPollStamp).TotalMilliseconds<200))return;
        g.LastSelectionPollStamp=Stopwatch.GetTimestamp();
        commandBusy=true;
        try
        {
            if(app==null||app.ConnectedToServer||app.ActiveView?.Type!=Renga.ViewType.ViewType_View3D||app.Project==null){StopGuard("Контекст Selection Guard изменился");return;}
            var p=app.Project;var m=p.Model;
            if(p.ProjectInfo.UniqueId!=g.ProjectId||m.Id!=g.ModelId){StopGuard("Проект Selection Guard изменился");return;}
            if(pending)
            {
                System.Threading.Volatile.Write(ref g.SelectionDirty,false);
                g.MaxSelectionDelayMs=Math.Max(g.MaxSelectionDelayMs,Stopwatch.GetElapsedTime(System.Threading.Interlocked.Read(ref g.SelectionEventStamp)).TotalMilliseconds);
            }
            var selected=app.Selection.GetSelectedObjects().Cast<int>().ToHashSet();g.SelectionPolls++;
            if(selected.Count==0)return;
            var c=m.GetObjects();var now=DateTimeOffset.UtcNow;
            var denied=new List<(int Id,Guid Guid)>();
            foreach(var id in selected)
            {
                var obj=c.GetById(id);if(obj==null)continue;
                var guid=obj.UniqueId;
                if(g.BaselinePins.ContainsKey(guid)&&!g.State.Policy.Can(guid,Right.All,now))denied.Add((id,guid));
            }
            if(pending)g.Report.Info($"SELECTION EVENT observed={g.SelectionEvents}; count={selected.Count}; restricted={denied.Count}; filter={g.FilterSelection}");
            if(!g.FilterSelection||denied.Count==0)return;
            // Deliberately optional: this prevents selecting protected assigned objects, even for inspection.
            var keep=selected.Except(denied.Select(x=>x.Id)).ToArray();
            app.Selection.SetSelectedObjects(keep);
            var actual=app.Selection.GetSelectedObjects().Cast<int>().ToHashSet();
            if(!actual.SetEquals(keep))
            {
                g.FilterSelection=false;g.Report.Check("Отложенная фильтрация выделения",false,"Renga не приняла ожидаемый состав; фильтр отключён.");
                return;
            }
            g.SelectionRepairs++;
            g.Report.Info($"SELECTION FILTER removed={denied.Count}; kept={keep.Length}; GUID={string.Join(",",denied.Select(x=>x.Guid))}");
            NoticeGuard(g,"RAC — ограничено выделение",$"Исключено защищённых объектов: {denied.Count}. Запросите нужные права или выключите экспериментальный фильтр для просмотра.",true,now,denied.Select(x=>x.Guid).ToArray(),Right.None);
        }
        catch(Exception ex){g.FilterSelection=false;g.Report.Check("Selection Guard",false,ex.ToString());}
        finally{commandBusy=false;}
    }
    private void ToggleSelectionGuard()
    {
        var g=guard??throw new InvalidOperationException("Сначала запустите Advanced — штатные действия или Guard на назначенных объектах.");
        if(g.Automatic)throw new InvalidOperationException("Автотест сам переключает фильтр.");
        if(!g.Advanced)StartAdvanced(g);
        g.FilterSelection=!g.FilterSelection;g.SelectionDirty=true;
        g.Report.Info("SELECTION FILTER enabled="+g.FilterSelection);
        Notify("Selection Guard",g.FilterSelection?"Эксперимент включён: чужие назначенные объекты исключаются из выделения. Это не строгие ACL.":"Выключен. Просмотр и выделение чужих объектов доступны.",g.FilterSelection);
    }
    private void AdvanceAdvanced(GuardRun g,Renga.IProject p,IModel m,Dictionary<Guid,Item> current,DateTimeOffset now)
    {
        if(!current.TryGetValue(g.Own,out var own)||!current.TryGetValue(g.Foreign,out var foreign))throw new InvalidOperationException("Тестовые объекты отсутствуют.");
        var key=(g.Foreign,"АР");var policy=g.State.Policy;var report=g.Report;
        var actual=app!.Selection.GetSelectedObjects().Cast<int>().ToHashSet();
        var both=new[]{own.Id,foreign.Id};
        bool WaitFor(bool condition)=>!condition && (now-g.SelectionPhaseStarted).TotalMilliseconds<1600;
        void Next(){g.AdvancedPhase++;g.SelectionPhaseStarted=DateTimeOffset.UtcNow;}
        void SelectBoth(){app.Selection.SetSelectedObjects(both);g.SelectionDirty=true;}
        switch(g.AdvancedPhase)
        {
            case 0: g.FilterSelection=false;SelectBoth();Next();break;
            case 1:
                if(WaitFor(actual.SetEquals(both)))return;
                report.Check("После Apply: смешанное выделение доступно без фильтра",actual.SetEquals(both),string.Join(",",actual));
                g.FilterSelection=true;g.SelectionDirty=true;Next();break;
            case 2:
                if(WaitFor(actual.SetEquals(new[]{own.Id})))return;
                report.Check("Отложенный фильтр оставляет АР, исключает ВК",actual.SetEquals(new[]{own.Id})&&g.SelectionRepairs>0);
                policy.Grants[key]=new Grant(Right.Move,now.AddMinutes(1));SelectBoth();Next();break;
            case 3:
                if(WaitFor(actual.SetEquals(new[]{own.Id})))return;
                report.Check("Move-only не открывает общее выделение для редактирования",actual.SetEquals(new[]{own.Id})&&policy.Can(g.Foreign,Right.Move,now)&&!policy.Can(g.Foreign,Right.Delete,now));
                policy.Grants[key]=new Grant(Right.All,now.AddMinutes(1));SelectBoth();Next();break;
            case 4:
                if(WaitFor(actual.SetEquals(both)))return;
                report.Check("При полном разрешении фильтр сохраняет оба объекта",actual.SetEquals(both));
                policy.Grants.Remove(key);g.SelectionDirty=true;Next();break;
            case 5:
                if(WaitFor(actual.SetEquals(new[]{own.Id})))return;
                report.Check("Отзыв права возвращает фильтрацию",actual.SetEquals(new[]{own.Id}));
                if(g.SelectionEvents>0)report.Check("События выделения фактически поступили",true,g.SelectionEvents.ToString());
                else report.Skip("Доставка события выделения","Событие не наблюдалось; таймер работал в режиме опроса.");
                g.FilterSelection=false;
                TestDeleteOnly(g,p,m,foreign,current,now);
                SelectBoth();Next();
                report.Info("Advanced selection phase complete; original Guard autotest follows.");break;
        }
    }
    private static void TestDeleteOnly(GuardRun g,Renga.IProject p,IModel m,Item foreign,Dictionary<Guid,Item> baseline,DateTimeOffset now)
    {
        var key=(foreign.Guid,"АР");var policy=g.State.Policy;
        policy.Grants[key]=new Grant(Right.Delete,now.AddMinutes(1));
        try
        {
            var eligible=CanRacDelete(g.State,foreign,g,now)&&foreign.Pinned&&!policy.Can(foreign.Guid,Right.Move,now)&&!policy.Can(foreign.Guid,Right.Edit,now);
            g.Report.Check("Delete-only: RAC разрешает свою команду, общий pin остаётся",eligible);
            g.Report.Check("Закрепление вне текущего Guard не обходится",!CanRacDelete(g.State,foreign,null,now));
            if(!eligible)return;
            var op=p.CreateOperation();op.Start();
            try
            {
                m.DeleteObjectById(foreign.Id);var after=Snapshot(m);
                g.Report.Check("Delete-only: удалён лишь разрешённый временный объект через API",baseline.Keys.Except(after.Keys).ToHashSet().SetEquals(new[]{foreign.Guid})&&after.All(x=>baseline.TryGetValue(x.Key,out var old)&&old==x.Value),"Не штатный Delete; операция будет отменена.");
            }
            finally{op.Rollback();}
            var restored=Snapshot(m);var ok=restored.Count==baseline.Count&&baseline.All(x=>restored.TryGetValue(x.Key,out var item)&&item==x.Value);
            g.Report.Check("Delete-only: rollback состав/ID/тип/pins",ok);
            if(!ok)throw new InvalidOperationException("Rollback Delete-only не подтверждён.");
        }
        finally{policy.Grants.Remove(key);}
    }
    private void RequestFromGuard(GuardRun g,Guid[] ids,Right rights)
    {
        Run("RAC — запрос доступа",()=>{
            if(guard!=g||g.Automatic)throw new InvalidOperationException("Сеанс защиты завершён.");
            var(p,m,s)=Context();if(p.ProjectInfo.UniqueId!=g.ProjectId||m.Id!=g.ModelId||s!=g.State)throw new InvalidOperationException("Проект изменился.");
            RequestFor(ids,rights);
        });
    }
    private void StopAdvanced(GuardRun g)
    {
        selectionTimer?.Stop();selectionTimer?.Dispose();selectionTimer=null;
        try{advancedSelection?.Dispose();}catch(Exception ex){g.Report.Info("Selection unsubscribe error: "+ex.Message);}advancedSelection=null;
        try{commandObserver?.Dispose();}catch(Exception ex){g.Report.Info("Command observer stop error: "+ex.Message);}commandObserver=null;
        if(!g.Advanced)return;
        g.Report.Info($"ADVANCED SUMMARY selectionEvents={g.SelectionEvents}; selectionPolls={g.SelectionPolls}; selectionRepairs={g.SelectionRepairs}; maxSelectionDispatchMs={g.MaxSelectionDelayMs:F1}; DeleteKeys={g.DeleteKeys}; CtrlZ={g.UndoKeys}; CtrlY={g.RedoKeys}; postedWM_COMMAND={g.CommandMessages}");
        if(g.Manual)
        {
            if(g.DeleteKeys>0)g.Report.Check("Наблюдение сообщения Delete",true,"Наличие сообщения не доказывает выполнение команды.");else g.Report.Skip("Наблюдение Delete","Сообщение не увидено на текущем потоке.");
            if(g.UndoKeys+g.RedoKeys>0)g.Report.Check("Наблюдение Ctrl+Z/Y",true,"Только сообщения UI.");else g.Report.Skip("Наблюдение Undo/Redo","Сообщения не увидены.");
        }
        g.Report.Skip("Перехват / отмена штатных команд", "Наблюдатель только читает сообщения текущего UI-потока. Контекстное меню, команды Qt, прямой API и зависимости могут обходить его.");
    }

    // Explicit, local manual diagnostics only. No global hook, no arbitrary key recording,
    // no synthetic input, no COM or disk I/O in callback, no message modification.
    private sealed class CommandObserver : IDisposable
    {
        private readonly GuardRun run;
        private readonly HookProc proc;
        private IntPtr hook;
        // If unhook fails, keep delegate alive until process exit, with run disabled.
        private static readonly List<CommandObserver> retained=new();
        private bool disposed;
        internal CommandObserver(GuardRun g)
        {
            run=g;proc=Observe;
            hook=SetWindowsHookExW(3,proc,IntPtr.Zero,GetCurrentThreadId());
            if(hook==IntPtr.Zero)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        private IntPtr Observe(int code,IntPtr wParam,IntPtr lParam)
        {
            try
            {
                if(!disposed&&code==0&&wParam==new IntPtr(1)&&lParam!=IntPtr.Zero)
                {
                    var msg=Marshal.PtrToStructure<NativeMessage>(lParam);
                    if(msg.Message==0x0100) // WM_KEYDOWN only, count three specific shortcuts
                    {
                        var key=msg.WParam.ToUInt64();
                        if(key==0x2E)run.DeleteKeys++;
                        else if((key==0x5A||key==0x59)&&(GetKeyState(0x11)&0x8000)!=0){if(key==0x5A)run.UndoKeys++;else run.RedoKeys++;}
                    }
                    else if(msg.Message==0x0111)run.CommandMessages++;
                }
            }catch{ /* observational callback must not escape into native code */ }
            return CallNextHookEx(hook,code,wParam,lParam);
        }
        public void Dispose(){if(disposed)return;disposed=true;if(hook!=IntPtr.Zero&&!UnhookWindowsHookEx(hook)){retained.Add(this);throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());}hook=IntPtr.Zero;}
        [StructLayout(LayoutKind.Sequential)]private struct NativeMessage{public IntPtr Hwnd;public uint Message;public UIntPtr WParam;public IntPtr LParam;public uint Time;public int X,Y;public uint Private;}
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]private delegate IntPtr HookProc(int code,IntPtr wParam,IntPtr lParam);
        [DllImport("user32.dll",SetLastError=true)]private static extern IntPtr SetWindowsHookExW(int id,HookProc proc,IntPtr module,uint thread);
        [DllImport("user32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]private static extern bool UnhookWindowsHookEx(IntPtr handle);
        [DllImport("user32.dll")]private static extern IntPtr CallNextHookEx(IntPtr handle,int code,IntPtr wParam,IntPtr lParam);
        [DllImport("user32.dll")]private static extern short GetKeyState(int key);
        [DllImport("kernel32.dll")]private static extern uint GetCurrentThreadId();
    }
}
