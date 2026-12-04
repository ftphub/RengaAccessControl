using System.Windows.Forms;

namespace RengaAccessControl;

public sealed partial class Plugin
{
    private System.Windows.Forms.Timer? nativeProbeTimer;
    private void PrepareNativeDelete()
    {
        if (nativeProbeTimer != null || autoTestRunning) throw new InvalidOperationException("Другой тест уже запущен.");
        var (project, model, _) = Context(); LocalOnly(app!);
        var before = Snapshot(model);
        if (before.Values.Any(x => x.Type != Renga.EntityTypes.Level && x.Type != Renga.EntityTypes.UndefinedObject))
            throw new InvalidOperationException("Откройте новый пустой локальный проект. Тест меняет модель.");
        var level = before.Values.FirstOrDefault(x => x.Type == Renga.EntityTypes.Level) ?? throw new InvalidOperationException("Уровень не найден.");
        if (!Confirm("Создать две тестовые колонны в пустой локальной модели и закрепить одну? После теста закройте модель БЕЗ сохранения. Нажмите Delete один раз, когда модуль сообщит о готовности.")) return;
        var report = new LabReport();
        report.Info("NATIVE DELETE: committed temporary columns. Close the disposable model without saving.");
        report.Info($"Renga={app!.VersionS}; model={model.Id}; project={project.ProjectInfo.UniqueId}");
        int ownId=0, foreignId=0; Guid ownGuid=Guid.Empty, foreignGuid=Guid.Empty;
        try
        {
            Transaction(project, () =>
            {
                var own=NewColumn(model,level.Id,0); var foreign=NewColumn(model,level.Id,3000);
                ownId=own.Id; ownGuid=own.UniqueId; foreignId=foreign.Id; foreignGuid=foreign.UniqueId;
                if (ownGuid==foreignGuid || before.ContainsKey(ownGuid) || before.ContainsKey(foreignGuid)) throw new InvalidOperationException("Неожиданные GUID.");
                own.Pinned=false; foreign.Pinned=true;
            });
            var initial = Snapshot(model);
            if(!initial.TryGetValue(ownGuid,out var a)||!initial.TryGetValue(foreignGuid,out var b)||a.Pinned||!b.Pinned) throw new InvalidOperationException("Подготовка пары не подтверждена.");
            report.Check("Подготовлены две колонны АР/ВК с разным закреплением",true,$"own={ownGuid}; foreign={foreignGuid}");
            app.Selection.SetSelectedObjects(new[]{ownId,foreignId});
            var actual=app.Selection.GetSelectedObjects().Cast<int>().ToHashSet();
            report.Info("Selection after request="+string.Join(",",actual));
            if (!actual.Contains(ownId)) throw new InvalidOperationException("Разрешённая колонна не выделена. Проверьте видимость/активный 3D-вид.");
            if (!actual.Contains(foreignId)) report.Skip("Смешанное выделение", "Закреплённая колонна не попала в выделение. Проверяется только фактически выбранная пара/подмножество.");
            else report.Check("Смешанное выделение",true);
            if (actual.Except(new[]{ownId,foreignId}).Any()) throw new InvalidOperationException("В выделении есть посторонние объекты.");
            var expectedModel=model.Id; var expectedProject=project.ProjectInfo.UniqueId;
            var until=DateTime.UtcNow.AddSeconds(90);
            nativeProbeTimer = new System.Windows.Forms.Timer { Interval=350 };
            nativeProbeTimer.Tick += (_,_) =>
            {
                try
                {
                    var (p,m,_) = Context();
                    if (app.ConnectedToServer || m.Id!=expectedModel || p.ProjectInfo.UniqueId!=expectedProject) { report.Skip("Штатный Delete", "Контекст изменился; наблюдение остановлено."); CompleteNative(report); return; }
                    var now=Snapshot(m);
                    var removed=initial.Keys.Except(now.Keys).ToHashSet();
                    if (removed.Count==0 && DateTime.UtcNow<until) return;
                    if (removed.Count==0) report.Skip("Штатный Delete", "За 90 секунд не обнаружено удаления. Неизвестно, была ли выполнена команда.");
                    else
                    {
                        report.Info("Removed="+string.Join(",",removed));
                        report.Check("Собственная колонна удалена",removed.Contains(ownGuid));
                        report.Check("Чужая закреплённая колонна сохранена",now.ContainsKey(foreignGuid));
                        report.Check("Нет посторонних удалений",!removed.Except(new[]{ownGuid,foreignGuid}).Any());
                        report.Info("Observed changes, not intercepted command; only valid if user pressed Delete as instructed.");
                    }
                    CompleteNative(report);
                }
                catch(Exception ex) { report.Check("Наблюдение Delete",false,ex.ToString()); CompleteNative(report); }
            };
            nativeProbeTimer.Start();
            Notify("RAC — готово к штатному Delete", "Нажмите Delete один раз в 3D-виде (не другие команды). Модуль сам запишет результат. Затем закройте тестовую модель без сохранения.");
        }
        catch(Exception ex) { report.Check("Подготовка штатного теста",false,ex.ToString()); CompleteNative(report); }
    }
    private void CompleteNative(LabReport report)
    {
        nativeProbeTimer?.Stop(); nativeProbeTimer?.Dispose(); nativeProbeTimer=null;
        report.Skip("Полноценные ACL", "Проверено наблюдаемое поведение закрепления; штатная команда не перехватывается.");
        string path=report.Save("NativeDelete"); Log("NATIVE TEST REPORT="+path);
        Notify("Штатный тест RAC завершён",$"PASS {report.Passed} / FAIL {report.Failed} / SKIP {report.Skipped}. Отчёт в папке Reports. Закройте тестовую модель без сохранения.", report.Failed>0);
    }
}
