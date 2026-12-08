using System;
using System.Threading.Tasks;

namespace Dzmac.Forms
{
    // All callers run on the owning form's UI thread.
    internal sealed class AdapterOperationGate
    {
        public bool IsActive { get; private set; }
        private bool _refreshPending;

        public bool DeferRefresh()
        {
            if (!IsActive)
            {
                return false;
            }

            _refreshPending = true;
            return true;
        }

        public async Task RunAsync(Func<Task> operation, Func<bool, Task> completed)
        {
            if (IsActive)
            {
                return;
            }

            IsActive = true;
            try
            {
                await operation();
            }
            finally
            {
                var refreshPending = _refreshPending;
                _refreshPending = false;
                IsActive = false;
                await completed(refreshPending);
            }
        }
    }
}
