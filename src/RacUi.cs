using System.Drawing;
using System.Windows.Forms;

namespace RengaAccessControl;

public sealed partial class Plugin
{
    private const string UiVersion = "0.1.2 RC";
    private const string UiAuthor = "kartashov_ma";
    private bool launcherOpen;
    private sealed record HubAction(string Key, string Title, string Detail, Action Handler);
    private sealed record HubGroup(string Title, string Detail, HubAction[] Actions);
    private void OpenLauncher(Action handler)
    {
        if (commandBusy || launcherOpen) return;
        launcherOpen = true;
        try { handler(); }
        catch (Exception ex) { Log("UI ERROR " + ex); Notify("RAC — ошибка", ex.Message, true); }
        finally { launcherOpen = false; }
    }
    private void ShowOperationHub() => ShowHub("Операции с моделью", "Проверяемые команды RAC · пилот", new HubGroup[]
    {
            new HubGroup("Основные операции", "Сначала выделите нужные элементы в 3D-виде. Права действуют только в командах RAC.", new HubAction[]
            {
                new HubAction("RAC — защищённое удаление (пилот)", "Удаление", "Удалить только разрешённые элементы выделения. Пилотная операция.", RacManagedDelete),
                new HubAction("RAC — защищённое перемещение (пилот)", "Перемещение", "Сместить выбранный объект по координатам X, Y, Z. Пилотная операция.", RacManagedMove),
                new HubAction("RAC — изменить параметр (пилот)", "Изменение параметра", "Изменить один поддерживаемый скалярный параметр. Пилотная операция.", RacManagedEdit)
            }),
            new HubGroup("Принадлежность", "Вспомогательные инструменты назначения и просмотра принадлежности.", new HubAction[]
            {
                new HubAction("RAC — создать колонну с автором (пилот)", "Создать колонну с автором", "Тестовое создание на единственном уровне; права назначает администратор.", RacCreateOwnedColumn),
                new HubAction("RAC — выделить неназначенные", "Найти неназначенные объекты", "Выделить поддерживаемые элементы без правила центральной политики.", RacUnassigned),
                new HubAction("RAC — записать раздел в свойства", "Обновить свойства раздела", "Записать принадлежность из политики в свойства выделенных элементов. Только администратор.", RacMetadata)
            })
    });
    private void ShowDiagnosticHub() => ShowHub("Диагностика", "Автотесты, отчёты и расширенные LAB-инструменты", new HubGroup[]
    {
            new HubGroup("Автотесты и отчёты", "Основные проверки RC. Тесты модели запускайте в новом пустом проекте.", new HubAction[]
            {
                new HubAction("RAC — автотест центральной политики", "Автотест центральной политики", "Проверка логики прав без изменения модели.", RacPolicySelfTest),
                new HubAction("Ownership — автоматический тест", "Автотест принадлежности", "Проверка свойств автора и раздела. Только пустой тестовый проект.", OwnershipAutoTest),
                new HubAction("Command — автоматический тест", "Автотест операций", "Проверка частичного удаления через API. Только пустой тестовый проект.", CommandAutoTest),
                new HubAction("Ownership — прочитать свойства выделения", "Читать свойства выделения", "Проверка сохранённых меток принадлежности.", OwnershipInspect),
                new HubAction("RAC — Windows SID / проект", "Windows SID и проект", "Идентификаторы для первичной настройки RAC.", RacIdentityInfo),
                new HubAction("RAC — архив последних отчётов", "Собрать ZIP отчётов", "Создать диагностический архив последних отчётов.", BundleRecentReports),
                new HubAction("Открыть папку отчётов", "Открыть папку отчётов", "Открыть локальную папку Reports.", OpenReports)
            }),
            new HubGroup("Перехват Delete", "LAB: экспериментальный перехват; не обеспечивает строгую защиту.", new HubAction[]
            {
                new HubAction("Command — перехват Delete: ручной тест", "Command — перехват Delete: ручной тест", "Экспериментальная диагностика. Используйте только тестовый проект.", CommandManualTest),
                new HubAction("Command — состояние", "Command — состояние", "Экспериментальная диагностика. Используйте только тестовый проект.", CommandStatus),
                new HubAction("Command — остановить и создать ZIP", "Command — остановить и создать ZIP", "Экспериментальная диагностика. Используйте только тестовый проект.", () => StopCommand("Остановлено пользователем"))
            }),
            new HubGroup("Совместная работа", "Наблюдение двух клиентов на отдельном опубликованном проекте.", new HubAction[]
            {
                new HubAction("Collaboration — начать наблюдение A/B", "Collaboration — начать наблюдение A/B", "Экспериментальная диагностика. Используйте только тестовый проект.", StartCollaboration),
                new HubAction("Collaboration — контрольная точка", "Collaboration — контрольная точка", "Экспериментальная диагностика. Используйте только тестовый проект.", CollaborationCheckpoint),
                new HubAction("Collaboration — состояние", "Collaboration — состояние", "Экспериментальная диагностика. Используйте только тестовый проект.", CollaborationStatus),
                new HubAction("Collaboration — завершить и создать ZIP", "Collaboration — завершить и создать ZIP", "Экспериментальная диагностика. Используйте только тестовый проект.", () => StopCollaboration("Остановлено пользователем")),
                new HubAction("Collaboration — сравнить два ZIP", "Collaboration — сравнить два ZIP", "Экспериментальная диагностика. Используйте только тестовый проект.", CompareCollaborationBundles)
            }),
            new HubGroup("Guard / Advanced", "Локальные эксперименты с закреплением и выделением. Не для общей модели.", new HubAction[]
            {
                new HubAction("Advanced — автоматический тест", "Advanced — автоматический тест", "Экспериментальная диагностика. Используйте только тестовый проект.", AdvancedAutoTest),
                new HubAction("Advanced — штатные действия: диагностика", "Advanced — штатные действия: диагностика", "Экспериментальная диагностика. Используйте только тестовый проект.", AdvancedManualTest),
                new HubAction("Selection Guard — включить/выключить", "Selection Guard — включить/выключить", "Экспериментальная диагностика. Используйте только тестовый проект.", ToggleSelectionGuard),
                new HubAction("Guard — автоматический тест", "Guard — автоматический тест", "Экспериментальная диагностика. Используйте только тестовый проект.", GuardAutoTest),
                new HubAction("Guard — штатные действия: подготовить тест", "Guard — штатные действия: подготовить тест", "Экспериментальная диагностика. Используйте только тестовый проект.", GuardManualTest),
                new HubAction("Guard — включить на назначенных объектах", "Guard — включить на назначенных объектах", "Экспериментальная диагностика. Используйте только тестовый проект.", StartAssignedGuard),
                new HubAction("Guard — состояние", "Guard — состояние", "Экспериментальная диагностика. Используйте только тестовый проект.", GuardStatus),
                new HubAction("Guard — остановить и сохранить отчёт", "Guard — остановить и сохранить отчёт", "Экспериментальная диагностика. Используйте только тестовый проект.", () => StopGuard("Остановлено пользователем"))
            }),
            new HubGroup("Архив LAB", "Устаревшие тестовые инструменты. Не использовать на рабочей модели.", new HubAction[]
            {
                new HubAction("Автотест RAC — полный LAB", "Автотест RAC — полный LAB", "Экспериментальная диагностика. Используйте только тестовый проект.", AutoTest),
                new HubAction("Штатный Delete — подготовить тест", "Штатный Delete — подготовить тест", "Экспериментальная диагностика. Используйте только тестовый проект.", PrepareNativeDelete),
                new HubAction("RAC LAB — настройки", "RAC LAB — настройки", "Экспериментальная диагностика. Используйте только тестовый проект.", Settings),
                new HubAction("RAC — назначить АР", "RAC — назначить АР", "Экспериментальная диагностика. Используйте только тестовый проект.", () => Assign("АР")),
                new HubAction("RAC — назначить ВК", "RAC — назначить ВК", "Экспериментальная диагностика. Используйте только тестовый проект.", () => Assign("ВК")),
                new HubAction("RAC — закрепить чужие", "RAC — закрепить чужие", "Экспериментальная диагностика. Используйте только тестовый проект.", ApplyPins),
                new HubAction("RAC — вернуть закрепление", "RAC — вернуть закрепление", "Экспериментальная диагностика. Используйте только тестовый проект.", RestorePins),
                new HubAction("RAC — снимок ДО", "RAC — снимок ДО", "Экспериментальная диагностика. Используйте только тестовый проект.", Before),
                new HubAction("RAC — сравнить ПОСЛЕ", "RAC — сравнить ПОСЛЕ", "Экспериментальная диагностика. Используйте только тестовый проект.", After),
                new HubAction("RAC — проверка выделения", "RAC — проверка выделения", "Экспериментальная диагностика. Используйте только тестовый проект.", Inspect),
                new HubAction("RAC — запрос доступа", "RAC — запрос доступа", "Экспериментальная диагностика. Используйте только тестовый проект.", Request),
                new HubAction("RAC — защищённое удаление LAB", "RAC — защищённое удаление LAB", "Экспериментальная диагностика. Используйте только тестовый проект.", DeleteAllowed)
            })
    });
    private void ShowHub(string title, string subtitle, HubGroup[] groups)
    {
        HubAction? chosen = null;
        using (var f = RacUi.Window(title, subtitle, 790, 520))
        {
            var tabs = new TabControl { Dock = DockStyle.Fill };
            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 48, Padding = new Padding(6), WrapContents = false };
            var cancel = RacUi.Button("Закрыть"); cancel.DialogResult = DialogResult.Cancel;
            var run = RacUi.Button("Выполнить", true);
            var selected = new Dictionary<TabPage, ListBox>();
            foreach (var group in groups)
            {
                var page = new TabPage(group.Title) { BackColor = RacUi.Paper, Padding = new Padding(12) };
                var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
                var intro = new Label { Text = group.Detail, Dock = DockStyle.Fill, ForeColor = RacUi.Muted };
                var list = new ListBox { Dock = DockStyle.Fill, DisplayMember = nameof(HubAction.Title), IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, BorderStyle = BorderStyle.FixedSingle, BackColor = Color.White, Font = new Font("Segoe UI", 11), HorizontalScrollbar = true };
                list.ItemHeight = Math.Max(30, list.Font.Height + 14);
                list.DrawItem += (_, e) =>
                {
                    if (e.Index < 0 || e.Index >= list.Items.Count) return;
                    bool active = (e.State & DrawItemState.Selected) != 0;
                    using var brush = new SolidBrush(active ? Color.FromArgb(220, 239, 228) : e.Index % 2 == 0 ? Color.White : RacUi.Paper);
                    e.Graphics.FillRectangle(brush, e.Bounds);
                    var rect = new Rectangle(e.Bounds.X + 12, e.Bounds.Y, Math.Max(1, e.Bounds.Width - 24), e.Bounds.Height);
                    TextRenderer.DrawText(e.Graphics, ((HubAction)list.Items[e.Index]).Title, e.Font ?? list.Font, rect, active ? RacUi.Green : RacUi.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                    e.DrawFocusRectangle();
                };
                foreach (var item in group.Actions) list.Items.Add(item);
                var detail = new Label { Dock = DockStyle.Fill, Padding = new Padding(0, 10, 0, 0), ForeColor = RacUi.Muted };
                list.SelectedIndexChanged += (_, _) => { detail.Text = (list.SelectedItem as HubAction)?.Detail ?? "Выберите команду."; };
                if (list.Items.Count > 0) list.SelectedIndex = 0;
                layout.Controls.Add(intro, 0, 0); layout.Controls.Add(list, 0, 1); layout.Controls.Add(detail, 0, 2);
                page.Controls.Add(layout); tabs.TabPages.Add(page); selected[page] = list;
            }
            // Make stop/status easy to reach while a manual diagnostic is active.
            if (groups.Length > 2)
            {
                if (commandRun != null) { tabs.SelectedIndex = 1; selected[tabs.TabPages[1]].SelectedIndex = 1; }
                else if (collaboration != null) { tabs.SelectedIndex = 2; selected[tabs.TabPages[2]].SelectedIndex = 2; }
                else if (guard != null) { tabs.SelectedIndex = 3; selected[tabs.TabPages[3]].SelectedIndex = 6; }
            }
            run.Click += (_, _) => { if (tabs.SelectedTab != null && selected[tabs.SelectedTab].SelectedItem is HubAction item) { chosen = item; f.DialogResult = DialogResult.OK; f.Close(); } };
            bottom.Controls.Add(cancel); bottom.Controls.Add(run);
            f.Body.Controls.Add(tabs); f.Body.Controls.Add(bottom); f.CancelButton = cancel;
            if (f.ShowDialog() != DialogResult.OK) return;
        }
        // Close the chooser before calling any model operation or starting a manual test.
        if (chosen != null) Run(chosen.Key, chosen.Handler);
    }
    private void ShowAbout()
    {
        using var f = RacUi.Window("О модуле", "Renga Access Control", 640, 430);
        var info = new Label { Dock = DockStyle.Fill, Padding = new Padding(20), Text = "Автор и разработчик: " + UiAuthor + "\n\nВерсия: " + UiVersion + "\nC# · .NET 8 · x64 · Renga API 2.51\n\nЦентральная политика действует только в командах RAC.\nШтатные команды Renga не защищены полностью.\nТолько пилотные тестовые модели.", Font = new Font("Segoe UI", 11), ForeColor = RacUi.Ink };
        var close = RacUi.Button("Закрыть", true); close.Dock = DockStyle.Bottom; close.DialogResult = DialogResult.OK;
        f.Body.Controls.Add(info); f.Body.Controls.Add(close); f.AcceptButton = close; f.CancelButton = close; f.ShowDialog();
    }
}

internal static class RacUi
{
    internal static readonly Color Green = Color.FromArgb(29, 116, 79);
    internal static readonly Color Ink = Color.FromArgb(26, 42, 37);
    internal static readonly Color Muted = Color.FromArgb(80, 98, 91);
    internal static readonly Color Paper = Color.FromArgb(244, 248, 246);
    internal static Button Button(string text, bool primary = false)
    {
        var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(100, 34), FlatStyle = FlatStyle.Flat, BackColor = primary ? Green : Color.White, ForeColor = primary ? Color.White : Ink, Font = new Font("Segoe UI", 9), Padding = new Padding(8, 2, 8, 2), Margin = new Padding(4), UseVisualStyleBackColor = false };
        b.FlatAppearance.BorderColor = primary ? Green : Color.FromArgb(192, 209, 201);
        return b;
    }
    internal sealed class Shell : Form
    {
        internal Panel Body { get; } = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12), BackColor = Paper };
        internal Shell(string title, string subtitle, int width, int height)
        {
            Text = "Renga Access Control — " + title; StartPosition = FormStartPosition.CenterScreen;
            Width = width; Height = height; MinimumSize = new Size(Math.Min(width, 560), Math.Min(height, 340));
            AutoScaleMode = AutoScaleMode.Dpi; Font = new Font("Segoe UI", 10); BackColor = Paper; ForeColor = Ink;
            MinimizeBox = false; ShowInTaskbar = false;
            var header = new Panel { Dock = DockStyle.Top, Height = 76, BackColor = Green };
            var titleLabel = new Label { Text = title, Location = new Point(18, 8), AutoSize = true, Font = new Font("Segoe UI", 17, FontStyle.Bold), ForeColor = Color.White };
            var sub = new Label { Text = subtitle, Location = new Point(20, 45), AutoSize = true, ForeColor = Color.FromArgb(225, 241, 232), Font = new Font("Segoe UI", 9) };
            header.Controls.Add(titleLabel); header.Controls.Add(sub);
            var footer = new Label { Dock = DockStyle.Bottom, Height = 31, Text = "Renga Access Control  ·  0.1.2 RC  ·  kartashov_ma", TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(18, 0, 0, 0), ForeColor = Muted, BackColor = Color.White };
            Controls.Add(Body); Controls.Add(footer); Controls.Add(header);
        }
    }
    internal static Shell Window(string title, string subtitle, int width, int height) => new(title, subtitle, width, height);
    internal static FlowLayoutPanel Row() => new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, AutoScroll = true, Padding = new Padding(0, 4, 0, 0) };
    internal static TabPage Page(string title, string description, Control content, Control buttons)
    {
        var p = new TabPage(title) { BackColor = Paper, Padding = new Padding(12) };
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 48)); table.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); table.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));
        table.Controls.Add(new Label { Text = description, Dock = DockStyle.Fill, ForeColor = Muted }, 0, 0);
        content.Dock = DockStyle.Fill; table.Controls.Add(content, 0, 1); table.Controls.Add(buttons, 0, 2); p.Controls.Add(table); return p;
    }
    internal static int? ChooseRights(string title, int initial)
    {
        using var f = Window(title, "Укажите только необходимые разрешения", 500, 410);
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(14), WrapContents = false, AutoScroll = true };
        var edit = new CheckBox { Text = "Редактирование", Checked = (initial & 1) != 0, AutoSize = true, Margin = new Padding(4, 7, 4, 7) };
        var move = new CheckBox { Text = "Перемещение", Checked = (initial & 2) != 0, AutoSize = true, Margin = new Padding(4, 7, 4, 7) };
        var del = new CheckBox { Text = "Удаление", Checked = (initial & 4) != 0, AutoSize = true, Margin = new Padding(4, 7, 4, 7) };
        var ok = Button("Продолжить", true); var cancel = Button("Отмена"); cancel.DialogResult = DialogResult.Cancel;
        ok.Click += (_, _) => { if (edit.Checked || move.Checked || del.Checked) f.DialogResult = DialogResult.OK; else MessageBox.Show("Выберите хотя бы одно право.", "RAC"); };
        var row = new FlowLayoutPanel { AutoSize = true }; row.Controls.Add(ok); row.Controls.Add(cancel);
        panel.Controls.AddRange(new Control[] { edit, move, del, row }); f.Body.Controls.Add(panel); f.CancelButton = cancel; f.AcceptButton = ok;
        if (f.ShowDialog() != DialogResult.OK) return null;
        return (edit.Checked ? 1 : 0) | (move.Checked ? 2 : 0) | (del.Checked ? 4 : 0);
    }
}
