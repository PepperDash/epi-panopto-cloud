using PepperDash.Core;
using PepperDash.Essentials.Core;

namespace PepperDash.Essentials.PanoptoCloud
{
    public class PanoptoCloudStatusMonitor : StatusMonitorBase
    {
        private bool _isStarted;

        public PanoptoCloudStatusMonitor(IKeyed parent, long warningTime, long errorTime) : base(parent, warningTime, errorTime)
        {
            // IsOnline follows the status. It used to be written straight from each reply, while
            // the status itself stuck at OK after the first success and the timers never ran.
            StatusChange += (sender, args) => IsOnline = args.Status == MonitorStatus.IsOk;
        }

        public override void Start()
        {
            _isStarted = true;

            if (Status == MonitorStatus.IsOk)
                StopErrorTimers();
            else
                StartErrorTimers();
        }

        public override void Stop()
        {
            _isStarted = false;
            StopErrorTimers();
        }

        /// <summary>
        /// Report the outcome of a request.
        /// </summary>
        /// <remarks>
        /// A failure starts the warning and error timers rather than changing the status itself, so
        /// one slow reply does not take the recorder offline but a server that stays silent does.
        /// </remarks>
        public void SetOnlineStatus(bool isOnline)
        {
            if (isOnline)
            {
                Status = MonitorStatus.IsOk;
                IsOnline = true;
                StopErrorTimers();
                return;
            }

            // StartErrorTimers leaves timers that are already running alone, so repeated failures
            // count from the first one.
            if (_isStarted)
                StartErrorTimers();
        }
    }
}
