using System;
using System.Threading.Tasks;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// Many handlers are started without being awaited. The runtime says nothing when one of them fails: this does, once the
/// garbage collector finds the task nobody looked at.
/// </summary>
public static class ForgottenTasks
{
    public static void Watch()
    {
        TaskScheduler.UnobservedTaskException += (_, failure) =>
        {
            Log.ForContext(typeof(ForgottenTasks)).Error(failure.Exception, "A task nobody waited for failed");
            failure.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, failure) =>
        {
            Log.ForContext(typeof(ForgottenTasks)).Fatal(failure.ExceptionObject as Exception, "The server stops on an unhandled exception");
            Log.CloseAndFlush();
        };
    }
}
