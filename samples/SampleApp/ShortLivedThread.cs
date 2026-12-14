// Test hook (SAMPLE_SHORT_LIVED_THREAD): a thread that runs Work once and ends, so that a test
// can stop on a thread and then resume until that thread no longer exists. The line printed
// after Join says the thread is gone: the runtime reports a thread's exit to the debugger
// before the thread itself ends, so by then the debugger no longer lists it.
static class ShortLivedThread
{
    public static void Run()
    {
        var thread = new Thread(Work) { Name = "short-lived" };
        thread.Start();
        thread.Join();
        Console.WriteLine("short-lived thread exited");
    }

    static void Work()
    {
        Console.WriteLine("short-lived thread ran");
    }
}
