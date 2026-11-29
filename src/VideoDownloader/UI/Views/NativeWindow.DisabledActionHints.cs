using System.Windows.Controls;

namespace VideoDownloader.Native;

public sealed partial class NativeWindow
{
    private static string WaitForDownloadSessionHint=>ErrorMessages.Text(
        "Дождитесь завершения текущего сеанса скачивания.","Wait for the current download session to finish.");
    private static string CleanupRequiredHint=>ErrorMessages.Text(
        "Сначала завершите очистку выбранного задания.","Finish cleaning up the selected job first.");

    private void InitializeDisabledActionHints()
    {
        var check=K("ShowDisabledActionHintsCheck");
        check.Content=ErrorMessages.Text("Объяснять недоступные действия","Explain unavailable actions");
        DisabledActionHints.UsePreference(F<Button>("SpeedDebugButton"));
        void Apply()
        {
            _window.SetValue(DisabledActionHints.EnabledProperty,Check(check));
            SaveCheckpoint();
        }
        check.Checked+=(_,_)=>Apply();
        check.Unchecked+=(_,_)=>Apply();
    }

    private string? QueueActionBlockHint()
    {
        if(_legacyEngineBlocked)return ErrorMessages.Text(
            "Остановите прежний загрузчик и перезапустите приложение.","Stop the previous downloader and restart the application.");
        if(_checkpointReadOnly || _profileBackupRecoveryRequired)return ErrorMessages.Text(
            "Сначала восстановите доступ к сохранённой очереди.","Restore access to the saved queue first.");
        if(_dependencyOperationRunning)return ErrorMessages.Text(
            "Дождитесь завершения операции с компонентами.","Wait for the component operation to finish.");
        if(_startingSession && SessionState.Coordinator?.IsRunning!=true || _queueItemActionBusy ||
            _queueClearTask?.IsCompleted==false || _profileBackupBusy || _profileBackupReplaying ||
            _restoringSession || _closing || _appUpdateHandoff)
            return ErrorMessages.Text("Дождитесь завершения текущей операции приложения.",
                "Wait for the current application operation to finish.");
        return null;
    }

    private void RefreshDisabledActionHints(bool running)
    {
        void Hint(string name,string reason)=>DisabledActionHints.SetReason(F<Button>(name),reason);
        string? blocked=QueueActionBlockHint();
        string select=ErrorMessages.Text("Выберите строки в очереди.","Select rows in the queue.");
        string wait=WaitForDownloadSessionHint;
        Hint("StartButton",blocked??(running?wait:SessionState.Queue.Count==0
            ?ErrorMessages.Text("Добавьте ссылку в очередь.","Add a link to the queue.")
            :ErrorMessages.Text("В очереди нет заданий, готовых к запуску.","The queue has no jobs ready to start.")));
        Hint("RetryFailedButton",blocked??(running?wait:ErrorMessages.Text(
            "В очереди нет заданий с ошибками.","There are no failed jobs in the queue.")));
        Hint("ForgetQueueButton",blocked??(running?wait:HasVisibleQueueSelection?CleanupRequiredHint:select));
        Hint("ClearQueueButton",blocked??(running?wait:ErrorMessages.Text(
            "В очереди нет завершённых заданий.","There are no completed jobs in the queue.")));
        Hint("ClearAllQueueButton",blocked??(running?wait:ErrorMessages.Text("Очередь пуста.","The queue is empty.")));
        Hint("RemoveQueueButton",blocked??select);
        Hint("SkipQueueItemsButton",blocked??ErrorMessages.Text("Выберите незавершённое задание.","Select an unfinished job."));
        Hint("ResumeQueueItemsButton",blocked??ErrorMessages.Text("Выберите пропущенное задание.","Select a skipped job."));
        Hint("ResetQueueItemsButton",blocked??(HasVisibleQueueSelection?CleanupRequiredHint:select));
        Hint("QueueDiagnosticsButton",ErrorMessages.Text("Выберите одну строку очереди.","Select one row in the queue."));
        Hint("MediaSelectionButton",blocked??(Q.SelectedItems.Count!=1
            ?ErrorMessages.Text("Выберите одно видео в очереди.","Select one video in the queue.")
            :ErrorMessages.Text("Покажите превью выбранной строки. Формат можно менять до запуска задания.",
                "Show the selected row's preview. Its format can be changed before the job starts.")));
        Hint("OpenProfileBackupButton",blocked??(running?wait:ErrorMessages.Text(
            "Завершите редактирование и обслуживание профиля.","Finish editing or servicing the profile.")));
        string busy=blocked??ErrorMessages.Text("Дождитесь завершения текущей проверки или операции.",
            "Wait for the current check or operation to finish.");
        foreach(string name in new[]{"AddUrlButton","PasteClipboardButton","OpenListButton","SubscriptionsButton",
            "CheckAppUpdateButton","RefreshDepsButton","ReadinessRefreshButton","ReadinessInstallButton","InstallFfmpegButton","UpdateYtDlpButton"})
            Hint(name,running?wait:busy);
        Hint("InstallAppUpdateButton",blocked??(running?wait:_appUpdateBusy
            ?ErrorMessages.Text("Дождитесь проверки или подготовки обновления.","Wait for the update check or preparation to finish.")
            :_availableAppUpdate is null
                ?ErrorMessages.Text("Сначала проверьте, доступна ли новая версия.","Check whether a newer version is available first.")
                :ErrorMessages.Text("Завершите текущие операции перед обновлением.","Finish current operations before updating.")));
    }
}
