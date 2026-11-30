using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Binding=System.Windows.Data.Binding;
using HorizontalAlignment=System.Windows.HorizontalAlignment;
using Point=System.Windows.Point;
using ToolTip=System.Windows.Controls.ToolTip;

namespace VideoDownloader.UiTests;

internal sealed partial class UiScenario
{
    private static void TestToolTipTimers()
    {
        static void Require(bool condition,string message)
        {if(!condition)throw new InvalidOperationException("Tooltip timer WPF test: "+message);}

        var host=new Grid{Background=Brushes.Transparent};
        var window=new Window{Title="Tooltip timer regression",Width=380,Height=220,
            WindowStartupLocation=WindowStartupLocation.CenterScreen,ShowInTaskbar=false,Topmost=true,Content=host};
        // This is the same shared resource entry point used by MainWindow.xaml.
        window.Resources.MergedDictionaries.Add(new WindowThemeResources());
        try
        {
            window.Show();window.Activate();window.UpdateLayout();
            bool Ready()=>window.IsLoaded && window.IsActive && host.IsVisible;
            if(!Ready())
            {
                var loadedFrame=new DispatcherFrame();var loadClock=Stopwatch.StartNew();
                var loadedPoll=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(15)};
                loadedPoll.Tick+=(_,_)=>{if(Ready() || loadClock.Elapsed>TimeSpan.FromSeconds(1))loadedFrame.Continue=false;};
                loadedPoll.Start();try{Dispatcher.PushFrame(loadedFrame);}finally{loadedPoll.Stop();}
            }
            Require(Ready(),"The actual tooltip window must be loaded and active before native hover.");
            // Keep one HWND and move between two points inside its client area.
            // A leave message queued while closing a window must not cancel the next hover.
            foreach(string mode in new[]{"default","explicit shorter","bound maximum"})RunCase(mode);
        }
        finally{window.Close();}

        Console.WriteLine("PASS: native tooltip hover preserves overdue DispatcherTimer ticks, long reading time, explicit duration, binding and pointer dismissal");

        void Move(Point screen)
        {
            var point=new WaveformMouseInput.DevicePoint{X=(int)Math.Round(screen.X),Y=(int)Math.Round(screen.Y)};
            System.Windows.Forms.Cursor.Position=new System.Drawing.Point(point.X,point.Y);
            nint hwnd=new WindowInteropHelper(window).Handle;
            Require(WaveformMouseInput.ScreenToClient(hwnd,ref point),"Native hover needs client coordinates.");
            _=WaveformMouseInput.SendMessage(hwnd,0x0200,0,(point.Y<<16)|(point.X&0xffff));
        }

        void MoveToNeutralArea()=>Move(host.PointToScreen(new Point(24,host.ActualHeight/2)));

        void RunCase(string mode)
        {
            var tooltip=new ToolTip{Content="Длинную подсказку можно читать, пока указатель остаётся над кнопкой."};
            var button=new Button{Content="Подсказка",ToolTip=tooltip,Width=200,Height=50,
                HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
            // Let native MouseDevice/provider processing finish before opening
            // the popup; a zero delay can open reentrantly inside WM_MOUSEMOVE.
            ToolTipService.SetInitialShowDelay(button,100);
            ToolTipService.SetBetweenShowDelay(button,0);
            if(mode=="explicit shorter")ToolTipService.SetShowDuration(button,45_000);
            BindingExpressionBase? binding=null;
            if(mode=="bound maximum")binding=BindingOperations.SetBinding(button,ToolTipService.ShowDurationProperty,
                new Binding{Source=int.MaxValue});
            var shortTimer=new DispatcherTimer(DispatcherPriority.Send){Interval=TimeSpan.FromMilliseconds(1)};
            var hoverInput=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(30)};
            var frame=new DispatcherFrame();
            bool opened=false,opening=false,nativeMoveSeen=false,hoverAtOpening=false,firedWhileOpen=false;
            int timeout=0,durationAtOpening=0,ticks=0,earlyTicks=0,closes=0;double overdueMilliseconds=0;
            var sequence=new List<string>();
            void Record(string phase)
            {
                if(sequence.Count<16)sequence.Add($"{phase}: open={tooltip.IsOpen}, mouseOver={button.IsMouseOver}, pointer={System.Windows.Forms.Cursor.Position}");
            }
            tooltip.Opened+=(_,_)=>
            {
                opened=true;Record("opened");
                var clock=Stopwatch.StartNew();shortTimer.Start();
                // The native popup now exists. Its Opened callback returns to
                // PopupControlService BEFORE it creates the duration timer.
                // Arming in owner.ToolTipOpening would allow popup creation's
                // nested message processing to fire the short timer too early.
                Thread.Sleep(40);
                overdueMilliseconds=clock.Elapsed.TotalMilliseconds;Record("short timer overdue");
            };
            tooltip.Closed+=(_,_)=>{closes++;Record("closed");};
            shortTimer.Tick+=(_,_)=>
            {
                ticks++;Record("short timer tick");
                if(!opened || !tooltip.IsOpen){earlyTicks++;return;}
                shortTimer.Stop();firedWhileOpen=true;frame.Continue=false;
            };
            button.ToolTipOpening+=(_,_)=>
            {
                opening=true;hoverAtOpening=nativeMoveSeen && button.IsMouseOver;
                hoverInput.Stop();durationAtOpening=ToolTipService.GetShowDuration(button);Record("owner opening");
            };
            button.ToolTipClosing+=(_,_)=>Record("owner closing");
            button.MouseEnter+=(_,_)=>Record("mouse enter");
            button.MouseLeave+=(_,_)=>{nativeMoveSeen=false;Record("mouse leave");};
            button.MouseMove+=(_,e)=>
            {
                Point position=e.GetPosition(button);
                nativeMoveSeen=button.IsMouseOver && Math.Abs(position.X-button.ActualWidth/2)<2 &&
                    Math.Abs(position.Y-button.ActualHeight/2)<2;
            };
            System.Threading.Timer? watchdog=null;
            try
            {
                window.Dispatcher.Invoke(MoveToNeutralArea,DispatcherPriority.ContextIdle);
                host.Children.Add(button);host.UpdateLayout();
                window.Dispatcher.Invoke(()=>{},DispatcherPriority.ContextIdle);
                Require(button.IsLoaded && button.IsVisible,"The tooltip owner must be loaded and laid out before native hover.");
                Record("owner ready");
                Point target=button.PointToScreen(new Point(button.ActualWidth/2,button.ActualHeight/2));
                // The desktop can deliver a queued mouse-leave after a sent
                // WM_MOUSEMOVE. Restore only lost input before opening. Once
                // hover is acknowledged, WPF must open the actual tooltip itself.
                hoverInput.Tick+=(_,_)=>{if(!opening && !button.IsMouseOver)Move(target);};
                // A separate timeout closes only this fixture tooltip through a
                // normal public Dispatcher operation. It cannot make a late
                // short-timer tick count as success, nor extend the host deadline.
                watchdog=new System.Threading.Timer(_=>
                {
                    Interlocked.Exchange(ref timeout,1);
                    _=window.Dispatcher.BeginInvoke(DispatcherPriority.Send,new Action(()=>
                    {Record("watchdog closing");tooltip.IsOpen=false;frame.Continue=false;}));
                },null,TimeSpan.FromSeconds(2),Timeout.InfiniteTimeSpan);
                hoverInput.Start();
                Move(target);
                Dispatcher.PushFrame(frame);
                watchdog.Dispose();watchdog=null;
                Require(Volatile.Read(ref timeout)==0 && hoverAtOpening && opened && overdueMilliseconds>=30 && closes==0 && firedWhileOpen && tooltip.IsOpen,
                    $"The overdue short timer must fire while the actual {mode} tooltip remains open; opening={opening}; nativeHover={hoverAtOpening}; opened={opened}; overdue={overdueMilliseconds:F1}ms; duration={durationAtOpening}; ticks={ticks}; earlyTicks={earlyTicks}; closes={closes}; firedWhileOpen={firedWhileOpen}; timeout={timeout}; sequence=[{string.Join(" | ",sequence)}].");
                int expected=mode=="explicit shorter"?45_000:WindowThemeResources.ToolTipShowDurationMilliseconds;
                Require(durationAtOpening==expected && ToolTipService.GetShowDuration(button)==expected,
                    "Only the unsafe maximum default may be bounded; shorter explicit reading time must remain unchanged.");
                if(binding is not null)Require(ReferenceEquals(binding,BindingOperations.GetBindingExpressionBase(button,ToolTipService.ShowDurationProperty)),
                    "Bounding the effective duration must preserve its binding expression.");
                MoveToNeutralArea();
                var closedFrame=new DispatcherFrame();
                var closeDeadline=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
                closeDeadline.Tick+=(_,_)=>closedFrame.Continue=false;
                tooltip.Closed+=(_,_)=>closedFrame.Continue=false;
                // IsOpen can become false before popup fade-out/destruction.
                // Join the actual Closed event before moving to the next owner.
                if(closes==0)
                {
                    closeDeadline.Start();try{Dispatcher.PushFrame(closedFrame);}finally{closeDeadline.Stop();}
                }
                Require(closes>0 && !tooltip.IsOpen,"Moving the real pointer away must finish closing the native tooltip.");
            }
            finally
            {
                watchdog?.Dispose();hoverInput.Stop();shortTimer.Stop();tooltip.IsOpen=false;host.Children.Remove(button);
            }
        }
    }
}
