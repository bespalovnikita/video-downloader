using System.Net;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace VideoDownloader.Native;

public sealed partial class NativeWindow
{
    private bool _remoteQueueManagerOpen;

    private void OpenRemoteQueueManager()
    {
        if (_disposed || _closing || _appUpdateHandoff || _remoteDownloadConnectionCheck is not null ||
            _remoteDownloadSettingsWrite is not null || RejectProfileBackupMutation()) return;
        RemoteDownloadConnection connection;
        try { connection = CaptureRemoteDownloadConnection(F<PasswordBox>("RemoteDownloadPasswordBox").Password); }
        catch (ArgumentException error)
        {
            F<Expander>("RemoteDownloadSettingsExpander").IsExpanded=true;
            T("RemoteDownloadSettingsStatus").Text = ErrorMessages.ForException(error);
            B("RemoteDownloadAddressBox").Focus();
            return;
        }

        var dialog = new Window
        {
            Title = ErrorMessages.Text("Файловый менеджер серверной очереди", "Server queue file manager"),
            Owner = _window, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 820, Height = 460, MinWidth = 480, MinHeight = 300, ShowInTaskbar = false
        };
        WindowThemeController.Inherit(dialog, _window);
        OwnedWindowLayout.Attach(dialog, _window);

        var panel = new DockPanel { Margin = new Thickness(16) };
        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var selectionActions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var refresh = new Button { Content = ErrorMessages.Text("Обновить", "Refresh") };
        var first = new Button { Content = ErrorMessages.Text("К началу", "First page"), IsEnabled = false };
        var next = new Button { Content = ErrorMessages.Text("Далее", "Next page"), IsEnabled = false };
        var remove = new Button { IsEnabled = false };
        var prioritize = new Button { Content = ErrorMessages.Text("Поднять в очереди", "Move to front") };
        var play = new Button { Content = ErrorMessages.Text("Воспроизвести", "Play") };
        var pickup = new Button { Content = ErrorMessages.Text("Забрать сейчас", "Get now") };
        var receivedOnly = new CheckBox { Content = ErrorMessages.Text("Уже получено на ПК", "Already received on Windows"),
            Margin = new Thickness(6, 0, 0, 4), VerticalAlignment = VerticalAlignment.Center };
        foreach (var button in new[] { refresh, first, next })
        {
            button.Margin = new Thickness(0, 0, 6, 4);
            toolbar.Children.Add(button);
        }
        foreach (var button in new[] { pickup, play, prioritize, remove })
        {
            button.Margin = new Thickness(0, 0, 6, 4);
            selectionActions.Children.Add(button);
        }
        toolbar.Children.Add(receivedOnly);
        DockPanel.SetDock(toolbar, Dock.Top);
        panel.Children.Add(toolbar);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        var feedback = new ScrollViewer
        {
            Content = status, MaxHeight = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        DockPanel.SetDock(feedback, Dock.Bottom);
        panel.Children.Add(feedback);
        DockPanel.SetDock(selectionActions,Dock.Bottom);
        panel.Children.Add(selectionActions);
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserSortColumns = false,
            SelectionMode = DataGridSelectionMode.Extended, SelectionUnit = DataGridSelectionUnit.FullRow
        };
        AutomationProperties.SetName(grid, dialog.Title);
        AddColumn("Файл или источник", "File or source", nameof(RemoteQueueRow.Name), new DataGridLength(1, DataGridLengthUnitType.Star));
        AddColumn("Состояние", "Status", nameof(RemoteQueueRow.Status), DataGridLength.SizeToCells);
        AddColumn("Размер", "Size", nameof(RemoteQueueRow.Size), DataGridLength.SizeToCells);
        AddColumn("Доступен до", "Available until", nameof(RemoteQueueRow.Expires), DataGridLength.SizeToCells);
        panel.Children.Add(grid);
        dialog.Content = panel;

        using var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        string? current = null;
        string? following = null;
        bool busy = false;
        var queuedPickups = new Dictionary<DownloadItem,string>();
        bool handoffPickups=false;

        void AddColumn(string russian, string english, string property, DataGridLength width)
        {
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = ErrorMessages.Text(russian, english), Binding = new System.Windows.Data.Binding(property),
                Width = width, MinWidth = 90
            });
        }

        bool PickupAvailable()=>!_startingSession || SessionState.Coordinator?.IsRunning==true;

        void UpdateButtons()
        {
            var rows = grid.SelectedItems.OfType<RemoteQueueRow>().ToArray();
            var selected = rows.Length == 1 ? rows[0] : null;
            remove.Content = rows.Length > 1 ? ErrorMessages.Text("Удалить выбранные…", "Delete selected…")
                : ErrorMessages.Text("Удалить с VPS…", "Delete from VPS…");
            remove.IsEnabled = !busy && rows.Length > 0;
            prioritize.IsEnabled = !busy && selected?.Item.State == "queued";
            bool hasFile = rows.Any(row=>row.HasFile);
            pickup.IsEnabled = !busy && hasFile && PickupAvailable();
            play.IsEnabled = !busy && hasFile;
            selectionActions.Visibility=rows.Length>0?Visibility.Visible:Visibility.Collapsed;
            prioritize.Visibility=selected?.Item.State=="queued"?Visibility.Visible:Visibility.Collapsed;
            pickup.Visibility=play.Visibility=hasFile?Visibility.Visible:Visibility.Collapsed;
            receivedOnly.IsEnabled = !busy;
            refresh.IsEnabled = !busy;
            first.IsEnabled = !busy && current is not null;
            next.IsEnabled = !busy && following is not null;
            string wait=ErrorMessages.Text("Дождитесь ответа сервера.","Wait for the server to respond.");
            foreach(var control in new FrameworkElement[]{refresh,remove,prioritize,play,receivedOnly})
                DisabledActionHints.SetReason(control,wait);
            DisabledActionHints.SetReason(first,busy?wait:ErrorMessages.Text(
                "Вы уже на первой странице.","You are already on the first page."));
            DisabledActionHints.SetReason(next,busy?wait:ErrorMessages.Text(
                "Больше страниц нет.","There are no more pages."));
            DisabledActionHints.SetReason(pickup,busy?wait:ErrorMessages.Text(
                "Дождитесь запуска текущего сеанса скачивания.","Wait for the current download session to start."));
        }

        async Task LoadAsync(string? cursor, Func<Task<string>>? action = null)
        {
            if (busy || token.IsCancellationRequested) return;
            busy = true;
            UpdateButtons();
            status.Text = ErrorMessages.Text("Обращаемся к серверу…", "Contacting the server…");
            try
            {
                string message = action is null ? "" : await action();
                if (token.IsCancellationRequested) return;
                var page = await RemoteDownloadClient.ListQueueAsync(connection, cursor, token, receivedOnly.IsChecked == true);
                if (page.Jobs.Length == 0 && cursor is not null)
                {
                    cursor = null;
                    page = await RemoteDownloadClient.ListQueueAsync(connection, null, token, receivedOnly.IsChecked == true);
                }
                if (token.IsCancellationRequested) return;
                string? selectedId = (grid.SelectedItem as RemoteQueueRow)?.Item.Id;
                var rows = page.Jobs.Select(item => new RemoteQueueRow(item)).ToArray();
                grid.ItemsSource = rows;
                grid.SelectedItem = rows.FirstOrDefault(row => row.Item.Id == selectedId);
                current = cursor;
                following = page.Next;
                status.Text = message.Length > 0 ? message : rows.Length == 0
                    ? ErrorMessages.Text("Нет подходящих заданий.", "No matching jobs.") : "";
                if(page.UnclaimedBytes is >= 0 && page.UnclaimedLimitBytes is > 0)
                {
                    if(status.Text.Length>0)status.Text+=Environment.NewLine;
                    string used=(page.UnclaimedBytes.Value/1_000_000_000m).ToString("0.###");
                    status.Text+=ErrorMessages.Text($"Не получено на ПК — {used} из 15 ГБ.", $"Unclaimed on Windows — {used} of 15 GB.");
                }
                if (page.FreeDiskBytes is >= 0)
                {
                    string free = DisplayValueConverter.Bytes(page.FreeDiskBytes.Value);
                    if (status.Text.Length > 0) status.Text += " ";
                    status.Text += ErrorMessages.Text($"Свободно на VPS — {free}.", $"Free space on the VPS — {free}.");
                }
            }
            catch (Exception error) when (RemoteDownloadClient.IsRemoteFailure(error) ||
                error is UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException)
            {
                if (!token.IsCancellationRequested) status.Text = DescribeOperationFailure(error);
            }
            finally
            {
                busy = false;
                if (!token.IsCancellationRequested) UpdateButtons();
            }
        }

        grid.SelectionChanged += (_, _) => UpdateButtons();
        refresh.Click += async (_, _) => await LoadAsync(current);
        first.Click += async (_, _) => await LoadAsync(null);
        next.Click += async (_, _) => await LoadAsync(following);
        receivedOnly.Checked += async (_, _) => await LoadAsync(null);
        receivedOnly.Unchecked += async (_, _) => await LoadAsync(null);
        prioritize.Click += async (_, _) =>
        {
            if (grid.SelectedItems.Count != 1 || grid.SelectedItem is not RemoteQueueRow { Item.State: "queued" } row) return;
            await LoadAsync(current, async () =>
            {
                await RemoteDownloadClient.RaiseQueuePriorityAsync(connection, row.Item, token);
                return ErrorMessages.Text("Задание поднято в очереди.", "The job moved to the front of the queue.");
            });
        };
        async Task<string> PickupOneAsync(RemoteQueueRow row, RemoteDownloadJournal journal, DownloadOptions options,
            RemoteDownloadClient client)
        {
            if (row.Item.State == "completed" && journal.FindById(row.Item.Id) is { ReceivedLocally: false } assignment)
            {
                var localRow = SessionState.Queue.FirstOrDefault(item => item.Url == assignment.Request.Url);
                if (localRow is not null && SessionState.Coordinator is { IsRunning: true } coordinator)
                {
                    if (SessionState.TryStartRemotePickup(localRow,row.Item.Id,connection))
                        return ErrorMessages.Text("Передача добавлена в очередь Windows.", "The transfer joined the Windows queue.");
                    if (coordinator.IsPending(localRow))
                        return ErrorMessages.Text("Windows уже обрабатывает это задание.", "Windows is already working on this job.");
                }
                else if (localRow is { CanResume: true, ResumeState: null } && localRow.Status!="Completed")
                {
                    queuedPickups[localRow]=row.Item.Id;
                    return ErrorMessages.Text("Передача добавлена в очередь Windows.", "The transfer joined the Windows queue.");
                }
            }
            string path = await Task.Run(() => client.PickupAsync(row.Item, options.OutputDirectory,
                progress => _ = Dispatcher.BeginInvoke(() =>
                {
                    if (busy && !token.IsCancellationRequested)
                        status.Text = ErrorMessages.Text($"Получение файла — {progress.Percent:0}%.", $"Receiving the file — {progress.Percent:0}%.");
                }), token), token);
            _lifecycle.NotifyInformation("Video Downloader", ErrorMessages.Text(
                $"Сохранено на ПК: {Path.GetFileName(path)}", $"Saved on Windows: {Path.GetFileName(path)}"));
            try
            {
                using var acknowledgement = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await Task.Run(() => client.ConfirmPickupAsync(row.Item.Id, path, row.Item.Size!.Value,
                    acknowledgement.Token), acknowledgement.Token);
            }
            catch (Exception error) when (RemoteDownloadClient.IsRemoteFailure(error) || error is UnauthorizedAccessException)
            {
                return ErrorMessages.Text($"Файл сохранён: {path}. Подтверждение серверу пока не отправлено.",
                    $"File saved: {path}. The receipt has not reached the server yet.");
            }
            return ErrorMessages.Text($"Файл сохранён: {path}", $"File saved: {path}");
        }

        play.Click += async (_, _) =>
        {
            if(busy)return;
            var selected=grid.SelectedItems.OfType<RemoteQueueRow>().ToHashSet();
            var files=grid.Items.OfType<RemoteQueueRow>().Where(row=>row.HasFile && selected.Contains(row))
                .Select(row=>row.Item).ToArray();
            if(files.Length==0)return;
            try { await PlayRemoteFilesAsync(dialog, connection, files, token); }
            catch(Exception error) when(RemoteDownloadClient.IsRemoteFailure(error) || error is ArgumentException or
                InvalidOperationException or System.Net.Sockets.SocketException)
            {
                if(!token.IsCancellationRequested)status.Text=ErrorMessages.Text(
                    "Не удалось открыть файл для воспроизведения.","Could not open the file for playback.");
            }
        };
        pickup.Click += async (_, _) =>
        {
            var rows = grid.SelectedItems.OfType<RemoteQueueRow>().Where(row=>row.HasFile).ToArray();
            if (busy || rows.Length == 0 || !PickupAvailable()) return;
            await LoadAsync(current, async () =>
            {
                var journal = new RemoteDownloadJournal(_storage, connection, Log);
                await Task.Run(() => journal.Load(), token);
                var options = ReadOptions();
                options.PinOutputDirectory();
                using var client = new RemoteDownloadClient(connection, _storage, Log);
                var results = new List<string>();
                foreach(var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    string result;
                    try { result=await PickupOneAsync(row,journal,options,client); }
                    catch(Exception error) when(!token.IsCancellationRequested && (RemoteDownloadClient.IsRemoteFailure(error) ||
                        error is UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException))
                    { result=DescribeOperationFailure(error); }
                    results.Add(rows.Length==1?result:$"{row.Name} — {result}");
                }
                if(queuedPickups.Count>0)
                {
                    foreach(var result in results) Log(result);
                    handoffPickups=true;
                    dialog.Close();
                }
                return string.Join(Environment.NewLine,results);
            });
        };
        remove.Click += async (_, _) =>
        {
            var rows = grid.SelectedItems.OfType<RemoteQueueRow>().ToArray();
            if (busy || rows.Length == 0) return;
            string question = ErrorMessages.Text($"Удалить с VPS выбранные задания ({rows.Length})? Активные загрузки будут отменены.",
                $"Remove the selected jobs from the VPS ({rows.Length})? Active downloads will be cancelled.");
            if(rows.Length==1)question+=Environment.NewLine+rows[0].Name;
            long bytes=rows.Where(row=>row.HasFile).Sum(row=>Math.Clamp(row.Item.Size??0,0,15_000_000_000L));
            if(bytes>0)
            {
                string space=DisplayValueConverter.Bytes(bytes);
                question+=Environment.NewLine+ErrorMessages.Text($"Освободится до {space}.",$"Up to {space} will be freed.");
            }
            if (MessageBox.Show(dialog, question, dialog.Title, MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await LoadAsync(current, async () =>
            {
                int removed = 0;
                string? failure = null;
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        await RemoteDownloadClient.RemoveQueueItemAsync(connection, row.Item, token);
                        removed++;
                    }
                    catch (Exception error) when (!token.IsCancellationRequested && RemoteDownloadClient.IsRemoteFailure(error))
                    { failure=DescribeOperationFailure(error); }
                }
                return failure is null ? ErrorMessages.Text($"Удалено с VPS: {removed}.", $"Removed from the VPS: {removed}.") :
                    ErrorMessages.Text($"Удалено с VPS: {removed} из {rows.Length}. {failure}",
                        $"Removed from the VPS: {removed} of {rows.Length}. {failure}");
            });
        };
        dialog.Loaded += async (_, _) =>
        {
            refresh.Focus();
            await LoadAsync(null);
        };
        dialog.Closed += (_, _) => lifetime.Cancel();
        UpdateButtons();
        _remoteQueueManagerOpen = true;
        try { dialog.ShowDialog(); }
        finally { _remoteQueueManagerOpen = false; }
        if (handoffPickups && !_closing && !_disposed)
        {
            var options=ReadOptions();
            options.RemotePickupJobIds=queuedPickups.ToDictionary(pair=>pair.Key.Url,pair=>pair.Value,StringComparer.Ordinal);
            _ = StartWithConfirmationAsync(queuedPickups.Keys, queuedPickups.Keys.ToHashSet(),
                preparedOptions: options, serverOnly: true, reconnect: connection);
        }
    }

    private static string DescribeOperationFailure(Exception error)=>error is HttpRequestException or TimeoutException
        ? RemoteDownloadClient.DescribeConnectionFailure(error) : ErrorMessages.ForException(error);

    private sealed class RemoteQueueRow(RemoteQueueItem item)
    {
        public RemoteQueueItem Item { get; } = item;
        public bool HasFile => Item.State is "completed" or "received";
        public string Name => Item.Name is { Length: > 0 } name ? name : $"{Item.Source} [{Item.Id[..8]}]";
        public string Size => Item.Size is > 0 ? DisplayValueConverter.Bytes(Item.Size.Value) : "";
        public string Expires => Item.ExpiresAt is >= 0 and < 253402213200
            ? DateTimeOffset.FromUnixTimeSeconds((long)Item.ExpiresAt.Value).ToLocalTime().ToString("g") : "";
        public string Status => Item.State switch
        {
            "completed" => ErrorMessages.Text("Готово к получению", "Ready to receive"),
            "received" => ErrorMessages.Text("Получено на ПК", "Received on Windows"),
            "downloading" when Item.Progress == 100 => ErrorMessages.Text("Ожидание места", "Waiting for space"),
            "downloading" => ErrorMessages.Text("Скачивается", "Downloading") +
                (Item.Progress is >= 0 and <= 100 ? $" {Item.Progress.Value:0}%" : ""),
            _ => RemoteQueueStatus.Waiting(Item.WaitingReason) +
                (Item.Prioritized ? ErrorMessages.Text(" · Приоритет", " · Priority") : "")
        };
    }
}
