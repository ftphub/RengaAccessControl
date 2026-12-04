using System.Diagnostics;
using System.Text;
using System.Windows.Forms;
using IProject = Renga.IProject;
using IModel = Renga.IModel;

namespace RengaAccessControl;

public sealed partial class Plugin
{
    private static string ReportDir => Path.Combine(Path.GetDirectoryName(LogPath)!, "Reports");
    private bool autoTestRunning;
    private void OpenReports()
    {
        Directory.CreateDirectory(ReportDir);
        Process.Start(new ProcessStartInfo { FileName = ReportDir, UseShellExecute = true });
    }

    private sealed class LabReport
    {
        private readonly StringBuilder body = new();
        public int Passed, Failed, Skipped;
        public void Info(string text) => body.AppendLine("INFO | " + text);
        public void Check(string title, bool result, string details = "")
        { if (result) Passed++; else Failed++; body.AppendLine($"{(result ? "PASS" : "FAIL")} | {title} | {details}"); }
        public void Skip(string title, string reason) { Skipped++; body.AppendLine($"SKIP | {title} | {reason}"); }
        public void Test(string title, Func<bool> test)
        { try { Check(title, test()); } catch (Exception ex) { Check(title, false, ex.ToString()); } }
        public string Save(string kind = "AutoTest")
        {
            Directory.CreateDirectory(ReportDir);
            string path = Path.Combine(ReportDir, $"RAC-{kind}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
            File.WriteAllText(path, $"Renga Access Control 0.1.2 RC / LAB\r\n{DateTimeOffset.Now:O}\r\nPASS={Passed}; FAIL={Failed}; SKIP={Skipped}\r\n\r\n" + body, new UTF8Encoding(true));
            return path;
        }
    }

    private void AutoTest()
    {
        if (autoTestRunning || nativeProbeTimer != null) throw new InvalidOperationException("Другой тест уже запущен.");
        if (!Confirm("Автотест создаёт и удаляет временные объекты внутри операции с rollback.\n\nИспользуйте ТОЛЬКО новый пустой локальный проект. Не сохраняйте его после теста.\n\nЗапустить?")) return;
        autoTestRunning = true;
        var r = new LabReport();
        bool rollbackVerified = false;
        try
        {
            r.Info($"OS={Environment.OSVersion}; CLR={Environment.Version}; x64={Environment.Is64BitProcess}; STA={System.Threading.Thread.CurrentThread.GetApartmentState()}");
            r.Info($"Renga={app!.VersionS}; Product={app.ProductName}; ConnectedToServer={app.ConnectedToServer}");
            r.Info($"Interop={typeof(Renga.IApplication).Assembly.FullName}; utility={typeof(Renga.ActionEventSource).Assembly.FullName}");
            r.Check("API и 64-битный процесс", Environment.Is64BitProcess);
            TestPolicy(r);
            var (project, model, _) = Context();
            var baseline = Snapshot(model);
            r.Info($"ModelId={model.Id}; ProjectId={project.ProjectInfo.UniqueId}; Objects={baseline.Count}");
            foreach (var group in baseline.Values.GroupBy(x => x.Type)) r.Info($"ObjectType={group.Key}; Count={group.Count()}; Pinned={group.Count(x => x.Pinned)}");
            var level = baseline.Values.FirstOrDefault(x => x.Type == Renga.EntityTypes.Level);
            var wall = baseline.Values.FirstOrDefault(x => x.Type == Renga.EntityTypes.Wall);
            var fixture = baseline.Values.FirstOrDefault(x => x.Type == Renga.EntityTypes.PlumbingFixture);
            r.Info($"Wall present={wall != null}; PlumbingFixture present={fixture != null}; Level present={level != null}");
            r.Check("Чтение GUID/типов/закрепления", baseline.Values.All(x => x.Guid != Guid.Empty));
            r.Test("Чтение выделения", () => { var ids = app.Selection.GetSelectedObjects().Cast<int>().ToArray(); r.Info("Selected IDs=" + string.Join(",", ids)); return true; });
            if (app.ConnectedToServer) throw new InvalidOperationException("Подключение к серверу: модифицирующие тесты запрещены.");
            // Deliberately never mutate existing building objects, and refuse nonempty models.
            if (baseline.Values.Any(x => x.Type != Renga.EntityTypes.Level && x.Type != Renga.EntityTypes.UndefinedObject))
            {
                r.Skip("Транзакционные тесты", "В модели есть объекты, кроме уровней/UndefinedObject. Создайте новый пустой локальный проект.");
                if (wall != null && fixture != null) r.Info("Найдена реальная пара стена/сантехприбор; данные только прочитаны.");
            }
            else if (level == null) r.Skip("Транзакционные тесты", "Не найден уровень.");
            else rollbackVerified = TestTemporaryObjects(r, project, model, baseline, level.Id);
        }
        catch (Exception ex) { r.Check("Диагностика API/контекста", false, ex.ToString()); }
        finally
        {
            r.Skip("Штатный Delete и контекстное меню", "Нет документированного API запуска/перехвата штатной команды; SendKeys не используется.");
            r.Skip("Штатное перемещение и редактирование параметров", "Не эквивалентны программной проверке прав; нужны реальные команды интерфейса.");
            r.Skip("Синхронизация закрепления / 2 клиента", "Не проверяется в локальном тесте.");
            r.Skip("Геометрия, зависимости, сетевые разрешения", "Состав и закрепление проверяются; полная эквивалентность модели не доказана.");
            r.Info("Rollback verified (object IDs/types/pins only): " + rollbackVerified);
            try
            {
                var path = r.Save();
                Log($"AUTOTEST PASS={r.Passed} FAIL={r.Failed} SKIP={r.Skipped} REPORT={path}");
                Notify("Автотест RAC завершён", $"PASS {r.Passed} / FAIL {r.Failed} / SKIP {r.Skipped}. Отчёт: меню RAC → Открыть папку отчётов. Не сохраняйте тестовый проект.", r.Failed > 0);
            }
            finally { autoTestRunning = false; }
        }
    }

    private static void TestPolicy(LabReport r)
    {
        var p = new Policy(); var own = Guid.NewGuid(); var foreign = Guid.NewGuid(); var unknown = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        p.Sections[own] = "АР"; p.Sections[foreign] = "ВК";
        r.Check("Свой объект: Edit/Move/Delete", p.Can(own, Right.All, now));
        r.Check("Чужой объект: Edit/Move/Delete запрещены", new[]{Right.Edit,Right.Move,Right.Delete}.All(x => !p.Can(foreign,x,now)));
        r.Check("Не назначенный объект: запрет по умолчанию", !p.Can(unknown, Right.Delete, now));
        r.Check("Смешанное выделение: фильтр удаления", new[]{own,foreign}.Where(x=>p.Can(x,Right.Delete,now)).SequenceEqual(new[]{own}));
        p.Requests.Add(new(foreign,"АР",Right.Move,now));
        r.Check("Локальный запрос не выдаёт право", p.Requests.Count==1 && !p.Can(foreign,Right.Move,now));
        p.Grants[(foreign,"АР")] = new(Right.Move,now.AddMinutes(1));
        r.Check("Выдано только перемещение", p.Can(foreign,Right.Move,now) && !p.Can(foreign,Right.Edit,now) && !p.Can(foreign,Right.Delete,now));
        r.Check("Истечение разрешения", !p.Can(foreign,Right.Move,now.AddMinutes(2)));
        p.Grants.Clear(); r.Check("Отзыв права", !p.Can(foreign,Right.Move,now));
        p.UserSection="ВК"; r.Check("Переключение роли", p.Can(foreign,Right.All,now) && !p.Can(own,Right.Delete,now));
    }

    private static Renga.IModelObject NewColumn(IModel model, int levelId, double x)
    {
        var args = model.CreateNewEntityArgs();
        args.TypeId = Renga.EntityTypes.Column; args.HostObjectId = levelId;
        args.Placement3D = new Renga.Placement3D { Origin = new Renga.Point3D { X=x, Y=10000, Z=0 }, xAxis = new Renga.Vector3D { X=1,Y=0,Z=0 }, zAxis = new Renga.Vector3D { X=0,Y=0,Z=1 } };
        return model.CreateObject(args) ?? throw new InvalidOperationException("API не создал тестовую колонну.");
    }

    private bool TestTemporaryObjects(LabReport r, IProject project, IModel model, Dictionary<Guid,Item> baseline, int levelId)
    {
        var oldSelection = app!.Selection.GetSelectedObjects().Cast<int>().ToArray();
        var op = project.CreateOperation();
        bool started = false, rolledBack = false, equivalent = false;
        // Subscribe only during the probe; event handler never changes selection.
        int events = 0;
        Renga.SelectionEventSource? source = null;
        try
        {
            try { source = new Renga.SelectionEventSource(app.Selection); source.ModelSelectionChanged += (_,_) => events++; }
            catch (Exception ex) { r.Check("Подписка на событие выделения",false,ex.Message); }
            op.Start(); started = true;
            var own = NewColumn(model,levelId,10000); var foreign = NewColumn(model,levelId,15000);
            var ownId=own.Id; var foreignId=foreign.Id; var ownGuid=own.UniqueId; var foreignGuid=foreign.UniqueId;
            var created=Snapshot(model);
            r.Check("Создание двух независимых тестовых колонн", ownGuid!=foreignGuid && created.ContainsKey(ownGuid) && created.ContainsKey(foreignGuid), $"own={ownGuid}; foreign={foreignGuid}");
            if (ownGuid==foreignGuid || baseline.ContainsKey(ownGuid) || baseline.ContainsKey(foreignGuid) || !created.ContainsKey(ownGuid) || !created.ContainsKey(foreignGuid)) throw new InvalidOperationException("Невозможно однозначно идентифицировать временные объекты.");
            var p = new Policy(); p.Sections[ownGuid]="АР"; p.Sections[foreignGuid]="ВК";
            r.Info("Колонны используются как независимые суррогаты АР/ВК; настоящая сантехника требует стиля.");
            r.Test("Закрепление чужого объекта через API",()=> { foreign.Pinned=true; return model.GetObjects().GetById(foreignId).Pinned; });
            // Selection before commit is not guaranteed to be visible in the view. Report the actual result.
            try
            {
                app.Selection.SetSelectedObjects(new[]{ownId,foreignId});
                var selected=app.Selection.GetSelectedObjects().Cast<int>().ToHashSet();
                if (!selected.Contains(ownId)||!selected.Contains(foreignId)) r.Skip("Смешанное выделение в UI", "Оба временных объекта не попали в выделение до Apply (возможное ограничение API или закрепления). ID="+string.Join(",",selected));
                else
                {
                    r.Check("Смешанное выделение в UI",true);
                    // Outside the OnModelSelectionChanged callback.
                    app.Selection.SetSelectedObjects(new[]{ownId});
                    var filtered=app.Selection.GetSelectedObjects().Cast<int>().ToHashSet();
                    r.Check("Фильтрация выделения вне события",filtered.SetEquals(new[]{ownId}));
                }
            }
            catch(Exception ex) { r.Skip("Смешанное выделение в UI", "Внутри незавершённой операции: "+ex.Message); }
            r.Info("SelectionChanged events observed="+events+"; event count may be deferred by Renga.");
            // Delete only the permitted newly created object, not anything pre-existing.
            var expected = new[]{ownGuid,foreignGuid}.Where(id=>p.Can(id,Right.Delete,DateTimeOffset.UtcNow)).ToArray();
            if (!expected.SequenceEqual(new[]{ownGuid})) throw new InvalidOperationException("Некорректный фильтр прав.");
            model.DeleteObjectById(ownId);
            var after=Snapshot(model);
            r.Check("Частичное удаление через RAC API", !after.ContainsKey(ownGuid)&&after.ContainsKey(foreignGuid)&&after.Keys.ToHashSet().SetEquals(created.Keys.Except(expected)), "Не штатный Delete");
            // Pin is explicitly documented as bypassable via API. Check on a temporary object only.
            try
            {
                model.DeleteObjectById(foreignId);
                var remaining=Snapshot(model);
                bool removed=!remaining.ContainsKey(foreignGuid);
                r.Info("Direct API deletion of pinned temp object: removed="+removed+". This probes bypass, not ACL enforcement.");
                r.Check("Контроль обхода закрепления через API (ожидается возможность удаления)",removed);
            }
            catch(Exception ex) { r.Check("Контроль обхода закрепления через API",false,ex.ToString()); }
        }
        catch(Exception ex) { r.Check("Транзакционный тест",false,ex.ToString()); }
        finally
        {
            if (started)
            {
                try { op.Rollback(); rolledBack=true; r.Check("Rollback вызван",true); }
                catch(Exception ex) { r.Check("Rollback",false,ex.ToString()); }
            }
            try
            {
                var restored=Snapshot(model);
                equivalent=restored.Count==baseline.Count && baseline.All(kv=>restored.TryGetValue(kv.Key,out var item) && item==kv.Value);
                r.Check("Сверка GUID/ID/типа/закрепления после rollback",equivalent,$"before={baseline.Count}; after={restored.Count}");
            }
            catch(Exception ex) { r.Check("Сверка после rollback",false,ex.ToString()); }
            if(rolledBack && equivalent) r.Test("Восстановление исходного выделения",()=> { app.Selection.SetSelectedObjects(oldSelection); return app.Selection.GetSelectedObjects().Cast<int>().ToHashSet().SetEquals(oldSelection); });
            else r.Skip("Восстановление выделения", "Rollback/сверка не подтверждены.");
            try { source?.Dispose(); } catch(Exception ex) { r.Check("Отписка от событий",false,ex.Message); }
        }
        return rolledBack && equivalent;
    }
}
