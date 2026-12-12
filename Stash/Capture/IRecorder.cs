using System;
using System.Threading.Tasks;

namespace Stash.Capture
{
    /// <summary>A GIF or video recorder: StopAsync yields the finished file, or null on failure.</summary>
    internal interface IRecorder
    {
        TimeSpan Elapsed { get; }
        void Start();
        Task<string> StopAsync();
        void Cancel();
    }
}
