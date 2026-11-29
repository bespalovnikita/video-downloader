using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace VideoDownloader.Native;

public sealed partial class NativeWindow
{
    internal static async Task PlayRemoteFilesAsync(Window owner, RemoteDownloadConnection connection, IReadOnlyList<RemoteQueueItem> files,
        CancellationToken token)
    {
        string title=ErrorMessages.Text("Воспроизведение с VPS","Playback from VPS");
        var player=new Window
        {
            Title=title,
            Owner=owner, WindowStartupLocation=WindowStartupLocation.CenterOwner, Width=820, Height=560,
            MinWidth=460, MinHeight=320, ShowInTaskbar=false
        };
        WindowThemeController.Inherit(player,owner);
        OwnedWindowLayout.Attach(player,owner);
        var viewport=new ContentControl
        {
            HorizontalContentAlignment=System.Windows.HorizontalAlignment.Stretch,
            VerticalContentAlignment=VerticalAlignment.Stretch
        };
        var content=new DockPanel{Margin=new Thickness(12)};
        var controls=new DockPanel{Margin=new Thickness(0,8,0,0)};
        var toggle=new Button{IsEnabled=false,MinWidth=100,Content=ErrorMessages.Text("Пауза","Pause")};
        var seek=new Slider{IsEnabled=false,Minimum=0,Maximum=1,Margin=new Thickness(10,0,0,0),IsMoveToPointEnabled=true};
        var previous=new Button{Content=ErrorMessages.Text("Назад","Previous"),IsEnabled=false};
        var next=new Button{Content=ErrorMessages.Text("Далее","Next"),IsEnabled=false};
        var transport=new StackPanel{Orientation=System.Windows.Controls.Orientation.Horizontal};
        if(files.Count>1)transport.Children.Add(previous);
        transport.Children.Add(toggle);
        if(files.Count>1)transport.Children.Add(next);
        AutomationProperties.SetName(seek,ErrorMessages.Text("Позиция воспроизведения","Playback position"));
        var status=new TextBlock{Text=ErrorMessages.Text("Открываем видео на VPS…","Opening the video on the VPS…"),
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,0)};
        DockPanel.SetDock(status,Dock.Bottom);
        content.Children.Add(status);
        DockPanel.SetDock(controls,Dock.Bottom);
        DockPanel.SetDock(transport,Dock.Left);
        controls.Children.Add(transport);controls.Children.Add(seek);
        content.Children.Add(controls);content.Children.Add(viewport);
        player.Content=content;

        bool playing=true, syncing=false, dragging=false, closed=false, switching=false;
        int index=-1;
        Task trackChange=Task.CompletedTask;
        MediaElement? media=null;
        BoundedMediaProxy? proxy=null;
        CancellationTokenRegistration failure=default;
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(250)};

        void UpdateNavigation()
        {
            previous.IsEnabled=!switching && index>0;
            next.IsEnabled=!switching && index+1<files.Count;
            string wait=ErrorMessages.Text("Дождитесь открытия видео.","Wait for the video to open.");
            DisabledActionHints.SetReason(previous,switching?wait:ErrorMessages.Text(
                "Это первое видео в списке.","This is the first video in the list."));
            DisabledActionHints.SetReason(next,switching?wait:ErrorMessages.Text(
                "Это последнее видео в списке.","This is the last video in the list."));
        }
        void UpdateToggle()=>toggle.Content=playing?ErrorMessages.Text("Пауза","Pause"):ErrorMessages.Text("Играть","Play");
        void Fail(bool connectionFailed)
        {
            status.Text=connectionFailed
                ? ErrorMessages.Text("Не удалось прочитать файл с VPS. Проверьте, доступен ли он в очереди.",
                    "Could not read the file from the VPS. Check that it is still available in the queue.")
                : ErrorMessages.Text("Windows не смогла воспроизвести этот формат или кодек.",
                    "Windows could not play this format or codec.");
            toggle.IsEnabled=false;seek.IsEnabled=false;timer.Stop();
            DisabledActionHints.SetReason(toggle,status.Text);
            DisabledActionHints.SetReason(seek,status.Text);
        }
        async Task ClearTrackAsync()
        {
            timer.Stop();
            failure.Dispose();
            failure=default;
            var oldMedia=media;
            media=null;
            var oldProxy=proxy;
            proxy=null;
            var stopped=oldProxy?.DisposeAsync()??ValueTask.CompletedTask;
            if(oldMedia is not null)
            {
                try { oldMedia.Close(); }
                catch(InvalidOperationException) { }
                oldMedia.Source=null;
                viewport.Content=null;
            }
            await stopped;
        }
        async Task OpenTrackAsync(int target)
        {
            switching=true;
            UpdateNavigation();
            seek.IsEnabled=false;
            toggle.IsEnabled=false;
            string wait=ErrorMessages.Text("Дождитесь открытия видео.","Wait for the video to open.");
            DisabledActionHints.SetReason(toggle,wait);
            DisabledActionHints.SetReason(seek,wait);
            try
            {
                await ClearTrackAsync();
                if(closed || token.IsCancellationRequested)return;
                index=target;
                var file=files[index];
                string position=files.Count>1?$" ({index+1}/{files.Count})":"";
                player.Title=title+position+" — "+file.Name;
                status.Text=ErrorMessages.Text("Открываем видео на VPS…","Opening the video on the VPS…");
                seek.Value=0;
                dragging=false;
                playing=true;
                UpdateToggle();
                var bridge=RemoteDownloadClient.OpenPlayback(connection,file,token);
                proxy=bridge;
                var element=new MediaElement
                {
                    LoadedBehavior=MediaState.Manual,UnloadedBehavior=MediaState.Manual,
                    Stretch=Stretch.Uniform,Volume=1
                };
                media=element;
                viewport.Content=element;
                element.MediaOpened+=(_,_)=>
                {
                    if(!ReferenceEquals(media,element) || bridge.Failure is not null)return;
                    status.Text="";
                    toggle.IsEnabled=true;
                    if(element.NaturalDuration.HasTimeSpan && element.NaturalDuration.TimeSpan.TotalSeconds>0)
                    {
                        seek.Maximum=element.NaturalDuration.TimeSpan.TotalSeconds;
                        seek.IsEnabled=true;
                        timer.Start();
                    }
                    DisabledActionHints.SetReason(toggle,wait);
                    DisabledActionHints.SetReason(seek,ErrorMessages.Text(
                        "Перемотка для этого файла недоступна.","Seeking is unavailable for this file."));
                };
                element.MediaFailed+=(_,_)=>
                {
                    if(ReferenceEquals(media,element))Fail(bridge.Failure is not null);
                };
                element.MediaEnded+=(_,_)=>
                {
                    if(!ReferenceEquals(media,element))return;
                    playing=false;
                    UpdateToggle();
                    if(index+1<files.Count)
                        _=player.Dispatcher.BeginInvoke(()=>
                        {
                            if(ReferenceEquals(media,element))SwitchTo(index+1);
                        });
                };
                failure=bridge.FailureToken.Register(()=>_ = owner.Dispatcher.BeginInvoke(()=>
                {
                    if(!closed && ReferenceEquals(media,element))Fail(connectionFailed:true);
                }));
                element.Source=bridge.Address;
                element.Play();
            }
            catch(Exception error) when(RemoteDownloadClient.IsRemoteFailure(error) || error is ArgumentException or
                InvalidOperationException or System.Net.Sockets.SocketException)
            {
                if(!closed && !token.IsCancellationRequested)Fail(connectionFailed:proxy is null || proxy.Failure is not null);
            }
            finally
            {
                switching=false;
                if(!closed)UpdateNavigation();
            }
        }
        void SwitchTo(int target)
        {
            if(!closed && !switching && !token.IsCancellationRequested && (uint)target<(uint)files.Count)
                trackChange=OpenTrackAsync(target);
        }
        void ApplySeek()
        {
            if(seek.IsEnabled && media is {} element)element.Position=TimeSpan.FromSeconds(seek.Value);
        }
        seek.AddHandler(Thumb.DragStartedEvent,new DragStartedEventHandler((_,_)=>dragging=true));
        seek.AddHandler(Thumb.DragCompletedEvent,new DragCompletedEventHandler((_,_)=>{dragging=false;ApplySeek();}));
        seek.ValueChanged+=(_,_)=>{if(!syncing && !dragging)ApplySeek();};
        timer.Tick+=(_,_)=>
        {
            if(!seek.IsEnabled || dragging || media is not {} element)return;
            syncing=true;
            seek.Value=Math.Min(seek.Maximum,element.Position.TotalSeconds);
            syncing=false;
        };
        previous.Click+=(_,_)=>SwitchTo(index-1);
        next.Click+=(_,_)=>SwitchTo(index+1);
        toggle.Click+=(_,_)=>
        {
            if(media is not {} element)return;
            if(playing)element.Pause();
            else element.Play();
            playing=!playing;
            UpdateToggle();
        };
        player.Loaded+=(_,_)=>SwitchTo(0);
        player.Closed+=(_,_)=>{closed=true;timer.Stop();};
        try { player.ShowDialog(); }
        finally
        {
            closed=true;
            try { await trackChange; }
            finally { await ClearTrackAsync(); }
        }
    }
}
