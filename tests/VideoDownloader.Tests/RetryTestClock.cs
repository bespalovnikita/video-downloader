internal sealed class RetryTestClock : TimeProvider
{
    public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan dueTime,TimeSpan period)=>
        TimeProvider.System.CreateTimer(callback,state,dueTime>TimeSpan.Zero?dueTime/100:dueTime,period);
}
