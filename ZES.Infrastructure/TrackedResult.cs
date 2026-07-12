using System.Threading;
using System.Threading.Tasks;

namespace ZES.Infrastructure
{
    /// <summary>
    /// Track the underlying object with task completion
    /// </summary>
    /// <typeparam name="T">Underlying type</typeparam>
    /// <typeparam name="TResult">Tracking result type</typeparam>
    public class TrackedResult<T, TResult> : ITracked 
    {
        private readonly TaskCompletionSource<TResult> _tsc;
        private readonly CancellationTokenRegistration _registration;
        private int _registrationDisposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="TrackedResult{T,TResult}"/> class.
        /// </summary>
        /// <param name="value">Underlying value</param>
        /// <param name="token">Cancellation token</param>
        public TrackedResult(T value, CancellationToken token = default)
        {
            _tsc = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Value = value;
            if (token == CancellationToken.None || !token.CanBeCanceled) 
                return;
            
            _registration = token.Register(
                static state => ((TrackedResult<T, TResult>)state!).Complete(),
                this);
                
            if (_tsc.Task.IsCompleted)
                DisposeRegistration();
        }

        /// <summary>
        /// Gets wrapped value 
        /// </summary>
        public T Value { get; }
        
        /// <summary>
        /// Gets completion task
        /// </summary>
        public Task<TResult> Task => _tsc.Task;
        
        /// <inheritdoc />
        public Task Completed => Task;

        /// <summary>
        /// Set completion result
        /// </summary>
        /// <param name="result">Completion result</param>
        public void SetResult(TResult result)
        {
            if(_tsc.TrySetResult(result))
                DisposeRegistration();
        }

        /// <inheritdoc />
        public void Complete()
        {
            if(_tsc.TrySetResult(default(TResult)))
                DisposeRegistration();
        }

        /// <summary>
        /// Releases resources associated with the <see cref="TrackedResult{T,TResult}"/> instance,
        /// specifically the cancellation token registration if it exists.
        /// </summary>
        public void Dispose() => DisposeRegistration();

        private void DisposeRegistration()
        {
            if (Interlocked.Exchange(ref _registrationDisposed, 1) == 0)
                _registration.Dispose();
        }
    }
}