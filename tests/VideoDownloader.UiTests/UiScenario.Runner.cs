using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Xml;
using System.Runtime.InteropServices;
using System.Text;

namespace VideoDownloader.UiTests;

// Real WPF dispatcher/control test, isolated from the user's persistent data.
// Runs in its own WPF test host and never enters the product command line.
internal sealed partial class UiScenario
{
    public static void Run()
    {
        static void Stage(string status)
        {
            var location=Environment.GetEnvironmentVariable("VD_NATIVE_UI_TEST_RESULT");
            if(!string.IsNullOrWhiteSpace(location))File.WriteAllText(location,status);
        }
        Stage("creating temp folder");
        string root=Path.Combine(Path.GetTempPath(),"vd-native-ui-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Stage("creating WPF application");
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        using var queueOffers=new SubscriptionQueueOfferResponder();
        UiScenario? controller=null;
        Window? window=null;
        try
        {
            Stage("testing long-lived tooltips and overdue DispatcherTimer delivery");
            UiScenario.TestToolTipTimers();
            Stage("testing cold title ingress through metadata worker");
            UiScenario.TestColdTitleIngress(root);
            Stage("testing subscription preview prefetch after complete scans");
            UiScenario.TestSubscriptionPreviewPrefetch(root);
            Stage("testing subscription details and two shared preview images");
            UiScenario.TestSubscriptionDetailsPreview(root);
            Stage("testing subscription inbox search, status filters and compact layout");
            UiScenario.TestSubscriptionFilters(root);
            Stage("testing one aggregate queue offer after subscription checks");
            UiScenario.TestSubscriptionQueueOffer(root);
            Stage("testing explicit subscription requeue for historical states and mixed-selection choices");
            UiScenario.TestSubscriptionRequeue(root);
            Stage("testing three initial subscription actions, manual-ready honesty and complete historical admission");
            UiScenario.TestSubscriptionInitialActions(root);
            Stage("testing opt-in subscription scheduling, tray lifetime, guards and process cancellation");
            UiScenario.TestSubscriptionSchedule(root);
            Stage("testing Russian errors and original diagnostics");
            UiScenario.TestErrorLocalization(root);
            Stage("testing component progress labels, wrapping and status tooltips");
            UiScenario.TestDownloadProgressStatus();
            Stage("testing hover preview gallery and manual image navigation");
            UiScenario.TestPreviewGallery(root);
            Stage("testing automatic completed-video posters, shared gallery, stale attempts and joined file removal");
            UiScenario.TestLocalVideoPosters(root);
            Stage("testing local preview recovery beyond startup bounds and expired cache");
            UiScenario.TestLocalPosterSelectionReliability(root);
            Stage("testing Downloads preview selection and background sorting isolation");
            UiScenario.TestDownloadsPreviewSelection(root);
            Stage("testing resizable panel layout and restored widths");
            UiScenario.TestPanelLayout(root);
            Stage("testing Windows Contrast Themes, inherited editor colors and theme lifecycle");
            UiScenario.TestWindowContrastTheme();
            Stage("testing journal profiles, trace correlation and clipboard/export");
            UiScenario.TestJournalProfiles(root);
            Stage("testing per-job diagnostics, typed attempts, private ZIP and cancelled owner lifetime");
            UiScenario.TestJobDiagnostics(root);
            Stage("testing actual Windows profile backup ZIP, reviewed restore, rollback and late mutation guards");
            UiScenario.TestProfileBackup(root);
            Stage("testing filename-template tooltip and reference dialog");
            UiScenario.TestFilenameTemplateHelp(root);
            Stage("testing audio-track controls and saved settings");
            UiScenario.TestAudioTrackSettings(root);
            Stage("testing opt-in server downloads and user-protected local settings");
            UiScenario.TestRemoteDownloadSettings(root);
            Stage("testing actual per-URL formats, fragments and restored selections");
            UiScenario.TestMediaSelection(root);
            Stage("testing multiple fragment drafts, ordering and whole-batch selection persistence");
            UiScenario.TestMultipleFragments(root);
            Stage("testing merged fragment output, explicit reencode consent and saved selection ownership");
            UiScenario.TestFragmentMergeSelection(root);
            Stage("testing fragment start/end frame cards, cancellation and optional failures");
            UiScenario.TestMediaSectionFrames(root);
            Stage("testing draggable fragment timeline, frame steps and synchronized range");
            UiScenario.TestFragmentTimeline(root);
            Stage("testing actual frame-grid buttons, boundary PNGs, checkpoint and yt-dlp publication");
            UiScenario.TestFragmentFrameConsistency(root);
            Stage("testing short video/audio clip controls, source positions and playback lifetime");
            UiScenario.TestMediaClipPlayback(root);
            Stage("testing measured audio waveforms, source-time boundary gestures and cancellation");
            UiScenario.TestMediaWaveform(root);
            Stage("testing searchable history, safe explicit file actions and background availability");
            UiScenario.TestHistoryLibrary(root);
            Stage("testing app update controls, idle handoff and checkpoint safety");
            UiScenario.TestAppUpdateControls(root);
            Stage("testing first-run readiness and component progress, cancellation and shutdown");
            UiScenario.TestDependencyControls(root);
            Stage("testing free disk space, pre-start consent and live warnings");
            UiScenario.TestDiskSpaceControls(root);
            Stage("testing completed queue playback and finished session clock");
            UiScenario.TestQueuePlaybackAndTimer(root);
            Stage("testing explicit out-of-order temporary download slots and nested history consent");
            UiScenario.TestOutOfOrderDownloads(root);
            Stage("testing active-first Downloads, background row transitions and preserved manual sorting/selection");
            UiScenario.TestDownloadsActiveFirst(root);
            Stage("testing queue search/status/subscription views and scoped actions while active");
            UiScenario.TestQueueFilters(root);
            Stage("testing safe queue record removal and explicit destructive file deletion");
            UiScenario.TestQueueRecordRemoval(root);
            Stage("testing manual input validation, exact duplicates and non-intrusive clipboard polling");
            UiScenario.TestInputFeedback(root);
            Stage("testing selected Skip/Resume, retained progress, worker handoff and skipped-aware Clear");
            UiScenario.TestQueueSkipResume(root);
            Stage("testing selected full reset, fresh metadata, owned cleanup and same-engine restart");
            UiScenario.TestQueueReset(root);
            Stage("testing duplicate-history dialog choices");
            UiScenario.TestDuplicateHistoryChoices(root);
            Stage("testing portable queue clipboard and file transfer");
            UiScenario.TestPortableQueueTransfer(root);
            Stage("testing ordinary ingress capacity before mutation and nested active-session dispatch");
            UiScenario.TestOrdinaryQueueCapacity(root);
            Stage("testing expanded legacy checkpoint recovery, protected export and explicit reduction/owned cleanup");
            UiScenario.TestExpandedQueueRecovery(root);
            Stage("testing startup recovery dialogs and empty-queue settings");
            VerifyStartupRecovery(root,Stage);
            using var input=File.OpenRead(Path.Combine(AppContext.BaseDirectory,"ui","MainWindow.xaml"));
            using var reader=XmlReader.Create(input);
            window=(Window)XamlReader.Load(reader);
            Stage("XAML loaded");
            controller=new UiScenario(window,new AppPersistence(Path.Combine(root,"profile")));
            Stage("controller constructed");
            window.Show();
            Stage("window shown");
            TextBox urlField=(TextBox)window.FindName("UrlInput")!;
            Button add=(Button)window.FindName("AddUrlButton")!;
            Button remove=(Button)window.FindName("RemoveQueueButton")!;
            DataGrid queue=(DataGrid)window.FindName("QueueGrid")!;

            static void Require(bool condition,string error)
            {
                if(!condition) throw new InvalidOperationException("WPF UI parity test failed: "+error);
            }
            static void PumpUntil(Func<bool> ready,TimeSpan budget,string error)
            {
                if(ready())return;
                var elapsed=System.Diagnostics.Stopwatch.StartNew();
                var frame=new System.Windows.Threading.DispatcherFrame();
                var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(20)};
                timer.Tick+=(_,_)=>{if(ready() || elapsed.Elapsed>=budget)frame.Continue=false;};
                timer.Start();
                try{System.Windows.Threading.Dispatcher.PushFrame(frame);}
                finally{timer.Stop();}
                Require(ready(),error);
            }

            // This Add/binding scenario uses known local metadata. Unseeded
            // public URLs would occupy the sole preview worker ahead of the
            // following disk-cache test for up to 30 seconds each. Cold ingress
            // is already exercised above against a controlled metadata fixture.
            foreach(string fixtureUrl in new[]{"https://example.com/one","https://example.com/two"})
                SeedTitlePreviewCache(controller._storage,new PreviewData(fixtureUrl,"","","",0,"",0,0,"","","",DateTime.UtcNow));
            urlField.Text="https://example.com/one https://example.com/two";
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Stage("Add clicked");
            Require(queue.Items.Count==2,"Add button must place both pasted URLs in the queue");
            Require(urlField.Text=="","Add button must clear the URL text field");
            Require((queue.Items[0] as DownloadItem)?.Url=="https://example.com/one","First URL must retain its order");
            Require((queue.Items[1] as DownloadItem)?.Url=="https://example.com/two","Second URL must retain its order");
            Require(window.Resources.Contains("QueueStatusTextStyle"),"Queue state colors must be present");
            Require(window.Resources.Contains("DownloadStatusTextStyle"),"Download state colors must be present");

            Stage("testing URL and background video title display modes");
            controller.TestTitleDisplay(root);

            Stage("testing tray visibility, protocol and native IPC");
            controller.TestTrayAndProtocolIngress(root);

            Stage("testing live Add while duplicate dialogs pump the dispatcher");
            controller.TestLiveAddDuringDuplicateDialog(root);

            Stage("testing manual subscriptions window and inbox queue actions");
            controller.TestSubscriptionsUi(root);

            Stage("testing Russian profile labels and legacy ID mapping");
            var profile=(ComboBox)window.FindName("ProfileCombo")!;
            Require(profile.Items.Count==5 &&
                    profile.Items.Cast<string>().SequenceEqual(ProfileCatalog.DisplayNames),
                "All five profiles must show localized Russian captions.");
            foreach(var id in new[]{"Universal","4K archive","MP4 compatibility","Music MP3","Subtitles archive"})
            {
                var caption=ProfileCatalog.Display(id);
                Require(ProfileCatalog.ToId(caption)==id,
                    "Russian profile captions must round-trip back to the saved English ID: "+id);
            }
            controller.ApplyOptions(new DownloadOptions{Profile="Music MP3",AudioOnly=true});
            Require((string)profile.SelectedItem=="Музыка MP3",
                "Old English checkpoint profile must restore with Russian label.");
            var options=controller.ReadOptions();
            Require(options.Profile=="Music MP3" && options.AudioOnly,
                "Russian music profile must preserve the canonical ID and audio-only preset.");

            Stage("testing all profile transitions through real WPF controls");
            foreach(var previous in ProfileCatalog.DisplayNames)
            foreach(var target in ProfileCatalog.DisplayNames)
            {
                profile.SelectedItem=previous;profile.SelectedItem=target;
                var actual=controller.ReadOptions();
                var expected=new DownloadOptions();ProfileCatalog.Apply(expected,target);
                Require(actual.Quality==expected.Quality && actual.Codec==expected.Codec && actual.Container==expected.Container &&
                    actual.AudioOnly==expected.AudioOnly && actual.Archive==expected.Archive && actual.AutoSubs==expected.AutoSubs &&
                    actual.WriteSubs==expected.WriteSubs && actual.EmbedSubs==expected.EmbedSubs &&
                    actual.EmbedThumbnail==expected.EmbedThumbnail && actual.EmbedMetadata==expected.EmbedMetadata && actual.EmbedChapters==expected.EmbedChapters,
                    "WPF profile must fully replace previous preset: "+previous+" -> "+target);
            }

            Stage("testing configured output directory");
            var queueActions=(Expander)window.FindName("QueueMoreActionsExpander")!;
            var subscriptionsButton=(Button)window.FindName("SubscriptionsButton")!;
            Require(!queueActions.IsExpanded && !queueActions.IsAncestorOf(subscriptionsButton),
                "Subscriptions must have an independent entry point while queue maintenance starts collapsed.");
            Require(((WrapPanel)window.FindName("DownloadSelectedActions")!).Visibility==Visibility.Collapsed,
                "The download toolbar must be hidden until one row is selected.");
            var outputButton=(Button)window.FindName("OpenOutputDirectoryButton")!;
            Require(outputButton.IsEnabled && (string)outputButton.Content=="📂 Открыть папку загрузок",
                "Output folder button must be visible and enabled without selecting a download.");
            var outputBox=(TextBox)window.FindName("OutputBox")!;
            outputBox.Text=Path.Combine(root,"my-downloads");
            var archive=(CheckBox)window.FindName("ArchiveCheck")!;
            archive.IsChecked=false;
            Require(controller.ConfiguredOutputDirectory()==outputBox.Text,
                "Open folder must resolve the configured output even before first download.");
            archive.IsChecked=true;
            Require(controller.ConfiguredOutputDirectory()==
                    Path.Combine(outputBox.Text,DateTime.Now.ToString("yyyy-MM-dd")),
                "Archive mode must point into the dated output subfolder.");
            archive.IsChecked=false;

            Stage("testing AppData settings directory button");
            var appSettings=(Button)window.FindName("OpenAppSettingsButton")!;
            Require(appSettings.IsEnabled && (string)appSettings.Content=="📁 Открыть папку настроек",
                "The settings button must be visible beside Register protocol.");
            var realSettingsPath=Path.GetDirectoryName(new AppPersistence(Path.Combine(root,"profile")).SessionPath)!;
            Require(realSettingsPath==Path.Combine(root,"profile") && Directory.Exists(realSettingsPath),
                "Native settings action should open the actual persistence folder, not the download output.");

            // Exercise the actual callback on a worker thread: reading a WPF
            // TextBox here used to throw before any metadata request could start.
            Stage("testing background preview cookies");
            var cookies=(TextBox)window.FindName("CookiesBox")!;
            cookies.Text=Path.Combine(root,"cookies.txt");
            Require(Task.Run(()=>controller.Preview.CookieSnapshot).GetAwaiter().GetResult()==cookies.Text,
                "Preview worker must read the current cookies without accessing WPF controls");
            cookies.Text="";
            Require(Task.Run(()=>controller.Preview.CookieSnapshot).GetAwaiter().GetResult()=="",
                "Preview worker must observe cookies being cleared");

            queue.SelectedItem=queue.Items[0];
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Stage("Remove clicked");
            Require(queue.Items.Count==1,"Remove button must delete only the selected queued URL");
            Require((queue.Items[0] as DownloadItem)?.Url=="https://example.com/two","Remove must preserve other entries");

            Stage("testing pending removal until worker cleanup acknowledgement");
            var pending=new DownloadItem{Url="https://example.com/cancel-before-start"};
            // The grid presents a filtered view; queue mutation belongs to the
            // actual session collection, while assertions below inspect the UI.
            controller.SessionState.Queue.Add(pending);
            Action<DownloadItem> notify=controller.Subject.OnRowChanged;
            using var cleanupEntered=new ManualResetEventSlim();
            using var allowCleanup=new ManualResetEventSlim();
            int cleanupGateTimedOut=0;
            var cancelSession=new DownloadCoordinator("must-not-launch",new AppPersistence(Path.Combine(root,"cancel-profile")),
                new DownloadOptions{Output=Path.Combine(root,"cancel-output"),Threads="1"},notify,_=>{},trace:record=>
                {
                    if(record.Event!="queued_cleanup_start")return;
                    cleanupEntered.Set();
                    if(!allowCleanup.Wait(TimeSpan.FromSeconds(10)))Interlocked.Exchange(ref cleanupGateTimedOut,1);
                });
            try
            {
                cancelSession.Add(pending);controller.SessionState.AttachCoordinator(cancelSession);
                const string deferredUrl="https://example.com/subscription-next-start";
                var accepted=controller.QueueSubscriptionUrls([deferredUrl],"subscription-test","123");
                var deferred=controller.SessionState.Queue.Single(row=>row.Url==deferredUrl);
                Require(accepted.SequenceEqual(new[]{deferredUrl}) && deferred.DeferredToNextStart &&
                    deferred.Status=="Queued" && deferred.SubscriptionId=="subscription-test" && deferred.SubscriptionName=="123" && cancelSession.Outstanding==1,
                    "Subscription import must stay queued until Start without entering the active coordinator");
                controller.SessionState.Queue.Remove(deferred);
                queue.SelectedItem=pending;
                // Even a still-Queued row belongs to this live coordinator:
                // its worker could publish before a destructive click returns.
                // Acknowledge the real native confirmation before testing the
                // independent cleanup owner's deliberately held completion.
                string deletionTitle=ErrorMessages.Text("Удалить загрузки","Delete downloads");
                uint deletionThread=GetCurrentThreadId();bool deletionConfirmed=false;
                var confirmation=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(20)};
                confirmation.Tick+=(_,_)=>
                {
                    if(DismissDialog(deletionThread,deletionTitle,6))
                    {deletionConfirmed=true;confirmation.Stop();}
                };
                using(var confirmationDeadline=new CancellationTokenSource())
                {
                    _=Task.Delay(TimeSpan.FromSeconds(8),confirmationDeadline.Token).ContinueWith(timed=>
                    {if(!timed.IsCanceled)DismissDialog(deletionThread,deletionTitle,7);},TaskScheduler.Default);
                    confirmation.Start();
                    try{remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}
                    finally{confirmationDeadline.Cancel();confirmation.Stop();}
                }
                Require(deletionConfirmed,"Removing a queued row owned by a live coordinator must obtain actual destructive confirmation");
                Stage("pending removal confirmed; waiting for cleanup owner");
                // Cancellation is asynchronous. Keep the real UI and any
                // pending input/preview continuations alive while the worker
                // reaches its deliberately held acknowledgement gate.
                PumpUntil(()=>cleanupEntered.IsSet,TimeSpan.FromSeconds(5),
                    "The real queued cleanup owner must start before its acknowledgement is released");
                Stage("queued cleanup owner entered; checking held acknowledgement");
                Require(Volatile.Read(ref cleanupGateTimedOut)==0,"The controlled queued cleanup gate must not expire before the pending-removal assertion");
                Require(queue.Items.Contains(pending) && pending.PendingRemoval && !pending.AttemptFinished,
                    "Remove must retain the row while cancellation is unacknowledged");
                allowCleanup.Set();
                Stage("queued cleanup acknowledgement released; starting coordinator join");
                var task=cancelSession.RunAsync();
                Stage("coordinator join started; waiting for cleanup notification and row removal");
                var cancellationFrame=new System.Windows.Threading.DispatcherFrame();
                var deadline=DateTime.UtcNow.AddSeconds(10);
                var poll=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(20)};
                poll.Tick+=(_,_)=>{if(task.IsCompleted && !queue.Items.Contains(pending) || DateTime.UtcNow>deadline)cancellationFrame.Continue=false;};
                poll.Start();
                try{System.Windows.Threading.Dispatcher.PushFrame(cancellationFrame);}finally{poll.Stop();}
                Stage("cleanup notification wait returned; checking completed removal");
                Require(task.IsCompletedSuccessfully && pending.AttemptFinished && !queue.Items.Contains(pending),
                    "Worker acknowledgement must finish removal and preserve the other queue row");
                Require(queue.Items.Count==1,"Cancelling one row must not remove another URL");
            }
            finally
            {
                allowCleanup.Set();
                Stage("disposing queued cancellation coordinator");
                var disposed=cancelSession.DisposeAsync().AsTask();
                // A failing assertion must not replace the bounded scene with
                // an unbounded UI-thread join that hides the original failure.
                try
                {
                    PumpUntil(()=>disposed.IsCompleted,TimeSpan.FromSeconds(10),
                        "Queued cancellation disposal must join its real cleanup owner");
                    disposed.GetAwaiter().GetResult();
                }
                finally{controller.SessionState.AttachCoordinator(null);}
                Stage("queued cancellation coordinator disposed");
            }

            Stage("testing tray");
            var lifecycle=controller.Subject.Lifecycle;
            var tray=lifecycle.TrayIcon;
            Require(tray!=null && tray.Visible,"Native WPF UI must expose a functioning tray icon");
            Require(tray!.Text.Length<=63,"Windows tray caption must respect the 63-character limit");

            // Checkpoint must be stored in the isolated test profile, never in
            // the user's actual %LOCALAPPDATA% directory.
            string checkpoint=Path.Combine(root,"profile","session.json");
            Require(File.Exists(checkpoint),"Queue actions must write a native v1 checkpoint");
            Stage("testing checkpoint");
            var restored=new AppPersistence(Path.Combine(root,"profile")).Restore();
            Require(restored?.Queue.Count==1,"New session checkpoint must restore the surviving queue row");

            Stage("testing live clipboard preview selection");
            controller.AddUrls(["https://example.com/clipboard"],true,true);
            Require(queue.Items.Count==2,"Clipboard addition must enqueue one new URL");
            Require((queue.SelectedItem as DownloadItem)?.Url=="https://example.com/clipboard",
                "Manual clipboard Paste must immediately select its new preview");
            Require(((TextBlock)window.FindName("PreviewTitle")!).Text=="Получаем метаданные…",
                "New clipboard URL must show preview loading state immediately");

            Stage("testing Windows shortcut import");
            string shortcut=Path.Combine(root,"example.url");
            File.WriteAllText(shortcut,"[InternetShortcut]\r\nURL=https://example.com/shortcut\r\n");
            var imported=InputIngressController.ReadInputFile(shortcut);
            Require(imported.SequenceEqual(new[]{"https://example.com/shortcut"}),
                "Windows .url shortcut must import the URL= field");

            Stage("testing native tray field order");
            controller.SessionState.SetPresentation(DateTime.Now,["https://example.com/clipboard"]);
            ((DownloadItem)queue.Items[0]).Status="Completed";
            var currentRows=controller.SessionState.CurrentRows();
            Require(currentRows.Length==1 && currentRows[0].Url=="https://example.com/clipboard",
                "Completion notifications and live metrics must share the current-session subset, excluding old successes");
            controller.Subject.UpdateState();
            Require(tray.Text.Contains(ErrorMessages.Text("Готово 0 Осталось 1 Ошибок 0","OK 0 Left 1 Err 0")),
                "Tray counts must be current-session only, ordered OK Left Err");

            Stage("testing shutdown");
            // Hold the worker completion task open, then exercise real window
            // Close events and dispatcher continuations. The first Close must
            // leave the app alive until the final result has been checkpointed.
            var cleanup=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.SessionState.TrackTask(cleanup.Task);
            bool closed=false;
            var frame=new System.Windows.Threading.DispatcherFrame();
            window.Closed+=(_,_)=>{closed=true;frame.Continue=false;};
            lifecycle.RequestExit();
            Require(!closed && window.IsVisible && !window.IsEnabled,
                "Exit must keep the window alive while worker cleanup is pending");
            var finalRow=(DownloadItem)queue.Items[0];
            finalRow.Status="Interrupted";finalRow.State="Cancelled";
            cleanup.SetResult();
            var timeout=new System.Windows.Threading.DispatcherTimer {
                Interval=TimeSpan.FromSeconds(10)
            };
            timeout.Tick+=(_,_)=>frame.Continue=false;
            timeout.Start();
            try { System.Windows.Threading.Dispatcher.PushFrame(frame); }
            finally { timeout.Stop(); }
            Require(closed,"Exit must close the window after cleanup completes");
            var finalSnapshot=new AppPersistence(Path.Combine(root,"profile")).Restore()!;
            Require(finalSnapshot.Queue[0].Status=="Interrupted" &&
                finalSnapshot.Queue[0].State=="Cancelled",
                "Exit must checkpoint the final cancelled result before closing");
            // PASS is set after the finally cleanup to catch shutdown crashes.
        }
        finally
        {
            Stage("dispose controller");
            controller?.Dispose();
            Stage("close WPF window");
            window?.Close();
            Stage("shutdown dispatcher");
            app.Shutdown();
            Stage("delete isolated test profile");
            try {Directory.Delete(root,true);}catch(IOException){}
        }
        Stage("PASS");
    }

    private static void VerifyStartupRecovery(string root,Action<string> stage)
    {
        static Window LoadWindow()
        {
            using var input=File.OpenRead(Path.Combine(AppContext.BaseDirectory,"ui","MainWindow.xaml"));
            using var reader=XmlReader.Create(input);
            return (Window)XamlReader.Load(reader);
        }
        var data=new AppPersistence(Path.Combine(root,"startup-profile"));
        var options=new DownloadOptions {Output=Path.Combine(root,"saved-output"),Cookies=Path.Combine(root,"cookies.txt"),Threads="7",Profile="Music MP3",AudioOnly=true,ShowVideoTitles=true};
        data.Save([],options);
        var window=LoadWindow();
        stage("recovery: restoring empty queue settings");
        using(var controller=new UiScenario(window,data))
        {
            var restored=controller.ReadOptions();
            if(restored.Output!=options.Output || restored.Cookies!=options.Cookies || restored.Threads!="7" || !restored.AudioOnly || !restored.ShowVideoTitles)
                throw new InvalidOperationException("Empty queues must restore saved settings without a dialog.");
        }
        window.Close();
        stage("recovery: empty queue settings restored");
        var subscriptions=new SubscriptionStore(Path.GetDirectoryName(data.SessionPath)!);
        var source=subscriptions.Add("https://example.invalid/recovery-source",false);
        const string missingTitleUrl="https://example.invalid/recovery-title";
        const string urlTitleUrl="https://example.invalid/recovery-url-title";
        const string realTitleUrl="https://example.invalid/recovery-real-title";
        const string upperTitleUrl="https://example.invalid/recovery-Video";
        const string lowerTitleUrl="https://example.invalid/recovery-video";
        subscriptions.ApplyScan(source.Id,new SubscriptionScan("Канал",
            [new DiscoveredMedia(missingTitleUrl,"Название из подписки"),new DiscoveredMedia(urlTitleUrl,"Название вместо URL"),
             new DiscoveredMedia(realTitleUrl,"Обнаруженное название"),new DiscoveredMedia(upperTitleUrl,"Другое видео")],"",""),[]);
        byte[] validSubscriptions=File.ReadAllBytes(subscriptions.Path);
        foreach(string url in new[]{missingTitleUrl,urlTitleUrl,realTitleUrl,lowerTitleUrl})
        {
            string cacheFile=Path.Combine(data.PreviewDir,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant()+".json");
            AppPersistence.AtomicWrite(cacheFile,System.Text.Json.JsonSerializer.Serialize(new {
                CacheVersion=1,PreviewFetchVersion=3,SavedAtUtc=DateTime.UtcNow,Url=url,Success=true,
                Title="",Uploader="",PlaylistTitle="",Duration=0,Extractor="",MaxHeight=0,MaxFps=0,
                Codecs="",DynamicRange="",ThumbnailBase64=""
            },AppPersistence.Json));
        }
        foreach(string recoveryCase in new[]{"valid","corrupt subscriptions","missing subscriptions","corrupt checkpoint"})
        {
            bool corrupt=recoveryCase=="corrupt checkpoint";
            if(recoveryCase=="missing subscriptions")File.Delete(subscriptions.Path);
            else if(recoveryCase=="corrupt subscriptions")File.WriteAllText(subscriptions.Path,"{invalid subscriptions");
            else File.WriteAllBytes(subscriptions.Path,validSubscriptions);
            var savedRows=new[]{
                new DownloadItem {Url=missingTitleUrl,SubscriptionId=source.Id,SubscriptionName="Legacy folder"},
                new DownloadItem {Url=urlTitleUrl,Title=urlTitleUrl,SubscriptionId=source.Id,SubscriptionName="Legacy folder"},
                new DownloadItem {Url=realTitleUrl,Title="Уже известное название",SubscriptionId=source.Id,SubscriptionName="Legacy folder"},
                new DownloadItem {Url=lowerTitleUrl,SubscriptionId=source.Id,SubscriptionName="Legacy folder"}
            };
            if(corrupt) File.WriteAllText(data.SessionPath,"{invalid checkpoint");
            else data.Save(savedRows,options);
            string before=File.ReadAllText(data.SessionPath);
            string title=corrupt?ErrorMessages.Text("Ошибка восстановления","Session recovery error"):ErrorMessages.Text("Восстановить предыдущую сессию","Restore previous session");
            int button=corrupt?1:6;
            uint thread=GetCurrentThreadId();
            Exception? failure=null;
            bool observed=false;
            var observer=new System.Windows.Threading.DispatcherTimer {Interval=TimeSpan.FromSeconds(2.5)};
            observer.Tick+=(_,_)=>
            {
                observer.Stop();observed=true;
                stage("recovery: observing "+title);
                try
                {
                    if(File.ReadAllText(data.SessionPath)!=before)
                        throw new InvalidOperationException("Recovery dialog must preserve the checkpoint while dispatcher timers are running.");
                }
                catch(Exception error) {failure=error;}
                finally {stage("recovery: dismissing "+title+" found="+DismissDialog(thread,title,button));}
            };
            using var watchdog=new CancellationTokenSource();
            _=Task.Delay(TimeSpan.FromSeconds(12),watchdog.Token).ContinueWith(task=>
            {
                if(!task.IsCanceled) stage("recovery: watchdog dismissal "+title+" found="+DismissDialog(thread,title,button));
            },TaskScheduler.Default);
            window=LoadWindow();UiScenario? controller=null;
            observer.Start();
            try
            {
                stage("recovery: constructing controller for "+title);
                controller=new UiScenario(window,data);
                stage("recovery: controller restored after "+title);
                if(!observed) throw new InvalidOperationException("Recovery dialog must keep the dispatcher responsive.");
                if(failure!=null) throw failure;
                if(corrupt && File.ReadAllText(data.SessionPath)!=before)
                    throw new InvalidOperationException("Invalid checkpoint must remain unchanged after closing the error dialog.");
                if(!corrupt)
                {
                    var rows=((DataGrid)window.FindName("QueueGrid")!).Items.Cast<DownloadItem>().ToArray();
                    if(rows.Length!=savedRows.Length)
                        throw new InvalidOperationException("Confirmed recovery must retain the saved queue.");
                    string[] expectedTitles=recoveryCase=="valid"
                        ? ["Название из подписки","Название вместо URL","Уже известное название",""]
                        : ["",urlTitleUrl,"Уже известное название",""];
                    if(!rows.Select(row=>row.Title).SequenceEqual(expectedTitles) ||
                        rows.Any(row=>row.SubscriptionId!=source.Id || row.SubscriptionName!="Legacy folder"))
                        throw new InvalidOperationException("Restored title repair must use exact subscription/URL pairs and preserve real titles and routing.");
                    if(controller.Subject.CheckpointReadOnly)
                        throw new InvalidOperationException("An unavailable optional subscription store must not block queue recovery.");
                    if(recoveryCase=="missing subscriptions" && File.Exists(subscriptions.Path) ||
                        recoveryCase=="corrupt subscriptions" && File.ReadAllText(subscriptions.Path)!="{invalid subscriptions")
                        throw new InvalidOperationException("Restoring titles must not recreate or overwrite the optional subscription store.");
                }
            }
            finally {watchdog.Cancel();observer.Stop();controller?.Dispose();window.Close();}
        }
    }

    private static bool DismissDialog(uint thread,string title,int button)
    {
        bool found=false;
        EnumThreadWindows(thread,(handle,_)=>
        {
            var caption=new StringBuilder(256);GetWindowTextW(handle,caption,caption.Capacity);
            if(caption.ToString()==title)
            {
                // OK-only message boxes support WM_CLOSE. The Yes/No question
                // needs an explicit Yes command because its close box is disabled.
                found=PostMessageW(handle,button==1?0x10u:0x111u,button==1?IntPtr.Zero:(IntPtr)button,IntPtr.Zero);
                return false;
            }
            return true;
        },IntPtr.Zero);
        return found;
    }
    private delegate bool EnumWindowsProc(IntPtr window,IntPtr argument);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread,EnumWindowsProc callback,IntPtr argument);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr window,StringBuilder text,int count);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr window,uint message,IntPtr wParam,IntPtr lParam);
}
