using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace VideoDownloader.Native;

public sealed partial class NativeWindow
{
    private static async Task PlayRemoteFileAsync(Window owner, RemoteDownloadConnection connection, RemoteQueueItem file,
        CancellationToken token)
    {
        await using var proxy=RemoteDownloadClient.OpenPlayback(connection,file,token);
        var player=new Window
        {
            Title=ErrorMessages.Text("Воспроизведение с VPS","Playback from VPS")+" — "+file.Name,
            Owner=owner, WindowStartupLocation=WindowStartupLocation.CenterOwner, Width=820, Height=560,
            MinWidth=460, MinHeight=320, ShowInTaskbar=false
        };
        WindowThemeController.Inherit(player,owner);
        OwnedWindowLayout.Attach(player,owner);
        var media=new MediaElement
        {
            LoadedBehavior=MediaState.Manual,UnloadedBehavior=MediaState.Manual,
            Stretch=Stretch.Uniform,Volume=1
        };
        var content=new DockPanel{Margin=new Thickness(12)};
        var controls=new DockPanel{Margin=new Thickness(0,8,0,0)};
        var toggle=new Button{IsEnabled=false,MinWidth=100,Content=ErrorMessages.Text("Пауза","Pause")};
        var seek=new Slider{IsEnabled=false,Minimum=0,Maximum=1,Margin=new Thickness(10,0,0,0),IsMoveToPointEnabled=true};
        AutomationProperties.SetName(seek,ErrorMessages.Text("Позиция воспроизведения","Playback position"));
        var status=new TextBlock{Text=ErrorMessages.Text("Открываем видео на VPS…","Opening the video on the VPS…"),
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,0)};
        DockPanel.SetDock(status,Dock.Bottom);
        content.Children.Add(status);
        DockPanel.SetDock(controls,Dock.Bottom);
        DockPanel.SetDock(toggle,Dock.Left);
        controls.Children.Add(toggle);controls.Children.Add(seek);
        content.Children.Add(controls);content.Children.Add(media);
        player.Content=content;

        bool playing=true, syncing=false, dragging=false;
        bool closed=false;
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(250)};
        void Fail()
        {
            status.Text=proxy.Failure is null
                ? ErrorMessages.Text("Windows не смогла воспроизвести этот формат или кодек.",
                    "Windows could not play this format or codec.")
                : ErrorMessages.Text("Не удалось прочитать файл с VPS. Проверьте, доступен ли он в очереди.",
                    "Could not read the file from the VPS. Check that it is still available in the queue.");
            toggle.IsEnabled=false;seek.IsEnabled=false;timer.Stop();
        }
        void UpdateToggle()=>toggle.Content=playing?ErrorMessages.Text("Пауза","Pause"):ErrorMessages.Text("Играть","Play");
        void ApplySeek(){if(seek.IsEnabled)media.Position=TimeSpan.FromSeconds(seek.Value);}
        seek.AddHandler(Thumb.DragStartedEvent,new DragStartedEventHandler((_,_)=>dragging=true));
        seek.AddHandler(Thumb.DragCompletedEvent,new DragCompletedEventHandler((_,_)=>{dragging=false;ApplySeek();}));
        seek.ValueChanged+=(_,_)=>{if(!syncing && !dragging)ApplySeek();};
        timer.Tick+=(_,_)=>
        {
            if(!seek.IsEnabled || dragging)return;
            syncing=true;
            seek.Value=Math.Min(seek.Maximum,media.Position.TotalSeconds);
            syncing=false;
        };
        media.MediaOpened+=(_,_)=>
        {
            status.Text="";
            toggle.IsEnabled=true;
            if(media.NaturalDuration.HasTimeSpan && media.NaturalDuration.TimeSpan.TotalSeconds>0)
            {
                seek.Maximum=media.NaturalDuration.TimeSpan.TotalSeconds;
                seek.IsEnabled=true;
                timer.Start();
            }
        };
        media.MediaFailed+=(_,_)=>Fail();
        media.MediaEnded+=(_,_)=>{playing=false;UpdateToggle();};
        toggle.Click+=(_,_)=>
        {
            if(playing)media.Pause();
            else media.Play();
            playing=!playing;
            UpdateToggle();
        };
        using var failure=proxy.FailureToken.Register(()=>_ = owner.Dispatcher.BeginInvoke(()=>
        { if(!closed)Fail(); }));
        player.Loaded+=(_,_)=>{media.Source=proxy.Address;media.Play();};
        player.Closed+=(_,_)=>
        {
            closed=true;timer.Stop();
            try { media.Close(); }
            catch(InvalidOperationException) { }
            media.Source=null;
        };
        player.ShowDialog();
    }
}
