using System.Drawing;
using System.Text;
using System.Windows.Forms;
using IProject = Renga.IProject;
using IModel = Renga.IModel;

namespace RengaAccessControl;

public sealed partial class Plugin : Renga.IPlugin
{
    private Renga.IApplication? app;
    private Renga.IUIPanelExtension? panel;
    private Renga.IDropDownButton? menu;
    private readonly List<Renga.IAction> actions = new();
    private readonly List<Renga.ActionEventSource> sources = new();
    private readonly Dictionary<(Guid, Guid), Session> sessions = new();
    private string folder = "";
    private Toast? toast;
    private static readonly string LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RengaAccessControl", "RAC-LAB.log");
    private sealed record Item(int Id, Guid Guid, Guid Type, bool Pinned);
    private sealed class Session
    {
        public Policy Policy { get; } = new();
        public Dictionary<Guid, bool> OriginalPins { get; } = new();
        public Dictionary<Guid, Item>? Before { get; set; }
        public HashSet<Guid> SelectedBefore { get; set; } = new();
        public HashSet<Guid> DeniedBefore { get; set; } = new();
    }

    public bool Initialize(string pluginFolder)
    {
        try
        {
            folder = pluginFolder;
            app = new Renga.Application();
            Log("INIT RAC " + UiVersion + " | author=" + UiAuthor + " | Renga=" + app.VersionS);
            panel = app.UI.CreateUIPanelExtension();
            menu = app.UI.CreateDropDownButton();
            var menuIcon = app.UI.CreateImage(); menuIcon.LoadFromFile(Path.Combine(folder, "shield.png")); menu.Icon = menuIcon;
            Add("Мои права", RacManagedInspect, "ui-rights.png", commandKey: "RAC — мои права на выделение");
            Add("Запросить права", RacManagedRequest, "ui-request.png", commandKey: "RAC — запрос прав (общий)");
            Add("Операции с моделью", ShowOperationHub, "ui-operations.png", launcher: true);
            menu.AddSeparator();
            Add("Администрирование", RacAdmin, "ui-admin.png", commandKey: "RAC — администрирование проекта");
            Add("Диагностика", ShowDiagnosticHub, "diagnostics.png", launcher: true);
            Add("О модуле", ShowAbout, "ui-about.png", launcher: true);
            panel.AddDropDownButton(menu);
            app.UI.AddExtensionToPrimaryPanel(panel);
            Log("INIT OK");
            return true;
        }
        catch (Exception ex) { Log("INIT FAIL " + ex); return false; }
    }

    private void Add(string name, System.Action handler, string iconFile = "shield.png", string? commandKey = null, bool launcher = false)
    {
        var a = app!.UI.CreateAction();
        a.DisplayName = name; a.ToolTip = name;
        var path = Path.Combine(folder, iconFile);
        if (File.Exists(path)) { var icon = app.UI.CreateImage(); icon.LoadFromFile(path); a.Icon = icon; }
        var source = new Renga.ActionEventSource(a);
        source.Triggered += (sender, args) => { if (launcher) OpenLauncher(handler); else Run(commandKey ?? name, handler); };
        actions.Add(a); sources.Add(source); menu!.AddAction(a);
    }

    private void Run(string name, System.Action f)
    {
        if (commandBusy) return;
        commandBusy = true;
        try
        {
            if (commandRun != null && !CommandGuardMenuAllowed(name))
                throw new InvalidOperationException("Сначала завершите Command LAB.");
            if (nativeProbeTimer != null && name.StartsWith("Command —", StringComparison.Ordinal))
                throw new InvalidOperationException("Сначала завершите предыдущий тест Delete.");
            if (collaboration != null && !CollaborationCommandAllowed(name))
                throw new InvalidOperationException("Сначала завершите наблюдение совместной работы.");
            if (guard != null && !GuardCommandAllowed(name))
                throw new InvalidOperationException("Guard активен. Сначала остановите его. Назначение, ручное закрепление и другие тесты отключены на время наблюдения.");
            Log("ACTION " + name); f();
        }
        catch (Exception ex) { Log("ERROR " + ex); Notify("RAC LAB — ошибка", ex.Message, true); }
        finally { commandBusy = false; }
    }

    private (IProject Project, IModel Model, Session State) Context()
    {
        if (app!.ActiveView?.Type != Renga.ViewType.ViewType_View3D)
            throw new InvalidOperationException("Откройте основной 3D-вид модели.");
        var project = app.Project ?? throw new InvalidOperationException("Откройте тестовый проект.");
        var model = project.Model;
        if (!sessions.TryGetValue((project.ProjectInfo.UniqueId, model.Id), out var s)) sessions[(project.ProjectInfo.UniqueId, model.Id)] = s = new Session();
        return (project, model, s);
    }
    private static Dictionary<Guid, Item> Snapshot(IModel model)
    {
        var c = model.GetObjects();
        var result = new Dictionary<Guid, Item>();
        foreach (int id in c.GetIds().Cast<int>())
        {
            var o = c.GetById(id) ?? throw new InvalidOperationException("Не удалось прочитать объект " + id);
            result.Add(o.UniqueId, new Item(id, o.UniqueId, o.ObjectType, o.Pinned));
        }
        return result;
    }
    private List<Item> Selected(IModel model)
    {
        var ids = app!.Selection.GetSelectedObjects().Cast<int>().ToHashSet();
        var items = Snapshot(model).Values.Where(x => ids.Contains(x.Id)).ToList();
        if (ids.Count != items.Count) throw new InvalidOperationException("Выделение не совпадает с основной моделью.");
        return items;
    }
    private static void LocalOnly(Renga.IApplication app)
    {
        if (app.ConnectedToServer || app.Project?.Shared == true) throw new InvalidOperationException("Операции LAB разрешены только на неопубликованной локальной копии, отключённой от сервера.");
    }
    private static bool Confirm(string message) => MessageBox.Show(message, "RAC LAB — тестовая модель", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    private void Assign(string section)
    {
        var (_, model, s) = Context(); var items = Selected(model);
        if (items.Count == 0) throw new InvalidOperationException("Выделите объект.");
        foreach (var o in items) { s.Policy.Sections[o.Guid] = section; Log($"ASSIGN {o.Guid} {o.Type} {section}"); }
        Notify("RAC LAB", $"Назначено {section}: {items.Count}. Правила действуют в текущем сеансе.");
    }
    private void Inspect()
    {
        var (_, model, s) = Context(); var items = Selected(model); var now = DateTimeOffset.UtcNow;
        var text = string.Join(Environment.NewLine, items.Select(o => $"ID {o.Id} | {s.Policy.Section(o.Guid)} | pin={o.Pinned} | Edit={s.Policy.Can(o.Guid, Right.Edit, now)} Move={s.Policy.Can(o.Guid, Right.Move, now)} Delete={s.Policy.Can(o.Guid, Right.Delete, now)} | {o.Guid}"));
        Log("SELECTION " + text); var denied = items.Count(o => !s.Policy.Can(o.Guid, Right.Delete, now));
        Notify("Проверка выделения", $"Выделено: {items.Count}. Без права удаления: {denied}. Подробнее в журнале.", denied > 0);
    }
    private static void Transaction(IProject project, System.Action body)
    {
        var op = project.CreateOperation(); op.Start();
        try { body(); op.Apply(); }
        catch { try { op.Rollback(); } catch (Exception e) { Log("ROLLBACK FAILED " + e); } throw; }
    }
    private void ApplyPins()
    {
        var (project, model, s) = Context(); LocalOnly(app!);
        if (!Confirm("Закрепление меняет модель. Продолжить только на одноразовой локальной копии?")) return;
        var targets = Snapshot(model).Values.Where(o => s.Policy.Sections.ContainsKey(o.Guid) && s.Policy.Section(o.Guid) != s.Policy.UserSection && !o.Pinned).ToList();
        var c = model.GetObjects();
        if (targets.Count > 0) Transaction(project, () => { foreach (var o in targets) c.GetById(o.Id).Pinned = true; });
        foreach (var o in targets) s.OriginalPins.TryAdd(o.Guid, o.Pinned);
        Log("PIN " + string.Join(",", targets.Select(x => x.Guid)));
        Notify("Эксперимент закрепления", $"Закреплено чужих назначенных объектов: {targets.Count}. Проверьте штатный Delete.");
    }
    private void RestorePins()
    {
        var (project, model, s) = Context(); LocalOnly(app!);
        if (!Confirm("Вернуть исходное закрепление объектов, изменённых LAB в текущем сеансе?")) return;
        var current = Snapshot(model); var c = model.GetObjects();
        var targets = s.OriginalPins.Where(kv => current.ContainsKey(kv.Key)).ToArray();
        if (targets.Length > 0) Transaction(project, () => { foreach (var kv in targets) c.GetById(current[kv.Key].Id).Pinned = kv.Value; });
        s.OriginalPins.Clear(); Notify("RAC LAB", $"Восстановлено: {targets.Length}.");
    }
    private void Before()
    {
        var (_, model, s) = Context(); var items = Selected(model); var now = DateTimeOffset.UtcNow;
        if (items.Count == 0) throw new InvalidOperationException("Сначала выделите тестовые объекты.");
        s.Before = Snapshot(model); s.SelectedBefore = items.Select(o => o.Guid).ToHashSet();
        s.DeniedBefore = items.Where(o => !s.Policy.Can(o.Guid, Right.Delete, now)).Select(o => o.Guid).ToHashSet();
        Log($"BEFORE count={s.Before.Count} selected={string.Join(",", s.SelectedBefore)} denied={string.Join(",", s.DeniedBefore)}");
        Notify("Снимок ДО", $"Выделено {items.Count}, защищаемых по правилам {s.DeniedBefore.Count}. Выполните штатное действие, затем нажмите «ПОСЛЕ».");
    }
    private void After()
    {
        var (_, model, s) = Context(); var b = s.Before ?? throw new InvalidOperationException("Сначала выполните «Снимок ДО».");
        var current = Snapshot(model); var missing = b.Keys.Except(current.Keys).ToHashSet();
        var denied = missing.Intersect(s.DeniedBefore).Count(); var own = missing.Intersect(s.SelectedBefore.Except(s.DeniedBefore)).Count();
        var collateral = missing.Except(s.SelectedBefore).Count(); var pinChanges = b.Keys.Intersect(current.Keys).Count(id => b[id].Pinned != current[id].Pinned);
        Log($"AFTER ownRemoved={own} deniedRemoved={denied} collateralRemoved={collateral} pinChanges={pinChanges} missing={string.Join(",",missing)} added={string.Join(",",current.Keys.Except(b.Keys))}");
        Notify("Результат штатной операции", $"Своих удалено: {own}; чужих удалено: {denied}; вне выделения: {collateral}; изменено закреплений: {pinChanges}. Геометрия не проверялась.", denied + collateral > 0);
    }
    private static bool CanRacDelete(Session s, Item item, GuardRun? g, DateTimeOffset now)
    {
        if(!s.Policy.Can(item.Guid,Right.Delete,now))return false;
        // Never bypass a user's original/manual pin. Only a pin set by this exact Guard
        // session can be bypassed by this explicitly authorized RAC command.
        return !item.Pinned || (g!=null&&g.State==s&&g.BaselinePins.TryGetValue(item.Guid,out var original)&&!original&&g.GuardOwnedPins.Contains(item.Guid));
    }
    private void DeleteAllowed()
    {
        var (project, model, s) = Context(); LocalOnly(app!);
        var projectId=project.ProjectInfo.UniqueId;var modelId=model.Id;var g=guard;
        if(g!=null&&(g.ProjectId!=projectId||g.ModelId!=modelId||g.State!=s))throw new InvalidOperationException("Guard относится к другому проекту.");
        var items=Selected(model);var now=DateTimeOffset.UtcNow;
        var allowed=items.Where(o=>CanRacDelete(s,o,g,now)).ToList();
        var deniedIds=items.Except(allowed).Where(o=>!s.Policy.Can(o.Guid,Right.Delete,now)).Select(o=>o.Guid).ToArray();
        int denied=items.Count-allowed.Count;
        System.Action? request=deniedIds.Length==0?null:()=>Run("RAC — запрос доступа",()=>{
            var(p,m,state)=Context();if(p.ProjectInfo.UniqueId!=projectId||m.Id!=modelId||state!=s)throw new InvalidOperationException("Проект изменился.");
            RequestFor(deniedIds,Right.Delete);
        });
        if(allowed.Count==0){Notify("Удаление запрещено",$"Нет разрешённых объектов. Не удалено: {denied}.",true,request);return;}
        if(!Confirm($"На одноразовой копии удалить разрешённые объекты ({allowed.Count}) собственной командой RAC? Заблокировано: {denied}. Геометрические зависимости не проверены полностью."))return;
        var(p2,m2,s2)=Context();LocalOnly(app!);
        if(p2.ProjectInfo.UniqueId!=projectId||m2.Id!=modelId||s2!=s||guard!=g)throw new InvalidOperationException("Контекст изменился.");
        var before=Snapshot(m2);var expected=allowed.Select(x=>x.Guid).ToHashSet();
        if(!expected.All(id=>before.TryGetValue(id,out var item)&&CanRacDelete(s,item,g,DateTimeOffset.UtcNow)))throw new InvalidOperationException("Права или состав объектов изменились.");
        Transaction(p2,()=>{
            foreach(var id in expected){
                var fresh=Snapshot(m2);
                if(!fresh.TryGetValue(id,out var actual)||!CanRacDelete(s,actual,g,DateTimeOffset.UtcNow))throw new InvalidOperationException("Объект исчез или право отозвано.");
                m2.DeleteObjectById(actual.Id);
            }
            var after=Snapshot(m2);
            if(!before.Keys.Except(after.Keys).ToHashSet().SetEquals(expected)||after.Keys.Except(before.Keys).Any()||!after.All(x=>before.TryGetValue(x.Key,out var old)&&old==x.Value))
                throw new InvalidOperationException("Побочное изменение состава/ID/типа/pins. Запрошен rollback; проверьте модель.");
        });
        Log($"DELETE RAC allowed={allowed.Count} denied={denied}");
        Notify("Удаление RAC",$"Удалено: {allowed.Count}. Не удалено: {denied}.",denied>0,request);
    }
    private void Request()
    {
        var (_, model, _) = Context(); RequestFor(Selected(model).Select(x=>x.Guid).ToArray(), Right.Delete);
    }
    private void RequestFor(Guid[] ids, Right initialRights)
    {
        var (project, model, s) = Context(); LocalOnly(app!);
        var projectId=project.ProjectInfo.UniqueId; var modelId=model.Id; var role=s.Policy.UserSection;
        var selected=Snapshot(model).Values.Where(x=>ids.Contains(x.Guid)).ToArray();
        if(selected.Length==0){Notify("RAC LAB", "Объекты больше не доступны.",true);return;}
        using var form = new Form { Text = "RAC LAB — локальный запрос", Width = 430, Height = 235, StartPosition = FormStartPosition.CenterScreen, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var edit = new CheckBox { Text = "Редактирование", AutoSize = true, Checked=initialRights.HasFlag(Right.Edit) }; var move = new CheckBox { Text = "Перемещение", AutoSize = true, Checked=initialRights.HasFlag(Right.Move) }; var delete = new CheckBox { Text = "Удаление", AutoSize = true, Checked = initialRights.HasFlag(Right.Delete) };
        var ok = new Button { Text = "Создать локальный запрос", AutoSize = true, DialogResult = DialogResult.OK };
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(12), WrapContents = false };
        layout.Controls.AddRange(new Control[] { new Label { Text = $"Демо: {selected.Length} объектов. Запрос попадёт в настройки этого ПК.", AutoSize = true }, edit, move, delete, ok }); form.Controls.Add(layout); form.AcceptButton = ok;
        if (form.ShowDialog() != DialogResult.OK) return;
        var rights = (edit.Checked ? Right.Edit : Right.None) | (move.Checked ? Right.Move : Right.None) | (delete.Checked ? Right.Delete : Right.None);
        if (rights == Right.None) return;
        var (p2,m2,s2)=Context(); LocalOnly(app!);
        if(p2.ProjectInfo.UniqueId!=projectId||m2.Id!=modelId||s2!=s||s.Policy.UserSection!=role) throw new InvalidOperationException("Контекст запроса изменился.");
        var live=Snapshot(m2); var now=DateTimeOffset.UtcNow;
        int n=0; foreach(var o in selected.Where(o=>live.ContainsKey(o.Guid))) {
            var missing=Right.None; foreach(var bit in new[]{Right.Edit,Right.Move,Right.Delete}) if(rights.HasFlag(bit)&&!s.Policy.Can(o.Guid,bit,now)) missing|=bit;
            if(missing==Right.None||s.Policy.Requests.Any(r=>r.ObjectId==o.Guid&&r.UserSection==role&&r.Rights==missing))continue;
            s.Policy.Requests.Add(new(o.Guid,role,missing,now)); n++;
        }
        Log($"REQUEST count={n} rights={rights}"); Notify("Локальные запросы LAB", $"Создано: {n}. Откройте настройки для имитации согласования.");
    }
    private void Settings()
    {
        var (_, _, s) = Context(); var p = s.Policy;
        if (guard?.Automatic == true) throw new InvalidOperationException("Настройки недоступны во время автотеста Guard.");
        using var f = new Form { Text = "Renga Access Control | 0.1.2 RC / LAB", Width = 840, Height = 410, StartPosition = FormStartPosition.CenterScreen };
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(12), WrapContents = false };
        var user = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 }; user.Items.AddRange(new object[]{"АР","ВК"}); user.SelectedItem = p.UserSection;
        var requests = new ListBox { Width = 775, Height = 150 }; void Refresh() { requests.Items.Clear(); foreach (var r in p.Requests) requests.Items.Add($"{r.UserSection} | {p.Section(r.ObjectId)} | {r.Rights} | {r.ObjectId}"); }
        Refresh(); var approve = new Button { Text = "Демо: заменить разрешение на 1 час", AutoSize = true };
        approve.Click += (_, _) => { var i = requests.SelectedIndex; if (i < 0) return; var r = p.Requests[i]; var k = (r.ObjectId, r.UserSection); var now = DateTimeOffset.UtcNow; p.Grants[k] = new Grant(r.Rights, now.AddHours(1)); p.Requests.RemoveAt(i); Log($"GRANT {r.ObjectId} {r.UserSection} {r.Rights}"); Refresh(); };
        var revoke = new Button { Text = "Отозвать все тестовые разрешения", AutoSize = true }; revoke.Click += (_, _) => { p.Grants.Clear(); Log("REVOKE ALL"); };
        var close = new Button { Text = "Применить роль и закрыть", AutoSize = true, DialogResult = DialogResult.OK };
        layout.Controls.AddRange(new Control[]{ new Label { Text = "ТЕСТОВЫЙ РЕЖИМ: не авторизация. Только локальные правила текущего сеанса.", AutoSize = true }, new Label { Text = "Тестовая роль", AutoSize = true }, user, new Label { Text = "Локальные запросы (имитация администратора)", AutoSize = true }, requests, approve, revoke, close });
        f.Controls.Add(layout); f.AcceptButton = close;
        if (f.ShowDialog() == DialogResult.OK && user.SelectedItem is string role) { p.UserSection = role; Log("ROLE " + role); }
    }
    private void Notify(string title, string message, bool warn = false, System.Action? request = null)
    {
        Log(title + " | " + message); if (toast is { IsDisposed: false }) toast.Close(); toast = new Toast(title, message, warn, request); toast.Show();
    }
    private static void Log(string text)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!); File.AppendAllText(LogPath, $"{DateTimeOffset.Now:O} {text}{Environment.NewLine}", Encoding.UTF8); } catch { }
    }
    public void Stop()
    {
        StopCommand("Выгрузка модуля", false);
        StopCollaboration("Выгрузка модуля", false);
        StopGuard("Выгрузка модуля", false);
        nativeProbeTimer?.Stop(); nativeProbeTimer?.Dispose(); nativeProbeTimer = null;
        if (toast is { IsDisposed: false }) toast.Close(); foreach (var source in sources) { if ((object)source is IDisposable d) d.Dispose(); } sources.Clear(); actions.Clear(); menu = null; panel = null; app = null; Log("STOP; pins are not automatically reverted");
    }
}

internal sealed class Toast : Form
{
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 8500 };
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80; return p; } }
    public Toast(string heading, string message, bool warn, System.Action? request = null)
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        Size = new Size(440, request==null?116:154); var area = Screen.FromPoint(Cursor.Position).WorkingArea; Location = new Point(area.Right - Width - 20, area.Bottom - Height - 20);
        BackColor = Color.FromArgb(30, 41, 59); ForeColor = Color.White;
        var bar = new Panel { Dock = DockStyle.Left, Width = 5, BackColor = warn ? Color.Goldenrod : Color.MediumSeaGreen };
        var label = new Label { Text = heading, Font = new Font("Segoe UI", 11, FontStyle.Bold), Location = new Point(18, 12), Size = new Size(406, 25), ForeColor = ForeColor };
        var body = new Label { Text = message, Font = new Font("Segoe UI", 9), Location = new Point(18, 40), Size = new Size(406, 68), ForeColor = ForeColor };
        Controls.AddRange(new Control[] { bar, label, body });
        if(request!=null){ var button=new Button{Text="Запросить права",Location=new Point(18,110),Size=new Size(180,30),FlatStyle=FlatStyle.Flat,ForeColor=Color.White,BackColor=Color.FromArgb(38,133,92)}; button.Click+=(_,_)=>{Close();request();}; Controls.Add(button); }
        timer.Tick += (_, _) => Close(); Shown += (_, _) => timer.Start(); FormClosed += (_, _) => { timer.Stop(); timer.Dispose(); };
    }
}
