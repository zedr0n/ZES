using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using Gridsum.DataflowEx;
using NodaTime;
using ZES.Infrastructure.Alerts;
using ZES.Infrastructure.Utils;
using ZES.Interfaces;
using ZES.Interfaces.Branching;
using ZES.Interfaces.Clocks;
using ZES.Interfaces.Domain;
using ZES.Interfaces.EventStore;
using ZES.Interfaces.Infrastructure;
using static ZES.Interfaces.Domain.ProjectionStatus;

#pragma warning disable CS4014

namespace ZES.Infrastructure.Projections
{
    /// Interface defining methods to manage projection sinks for a specific projection state.
    /// Represents the host responsible for adding and clearing sinks associated with a projection.
    /// Typically implemented by classes that manage observable state changes in projections.
    internal interface IProjectionSinkHost<in TState>
    {
        /// <summary>
        /// Adds a collection of projection sinks that will manage the projection's state
        /// and process events to update that state.
        /// </summary>
        /// <param name="sinks">The collection of projection sinks to be added.</param>
        void AddSinks(IEnumerable<IProjectionSink<TState>> sinks);

        /// <summary>
        /// Clears all registered projection sinks from the current projection.
        /// </summary>
        void ClearSinks();
    }

    /// <inheritdoc cref="IProjectionRuntime{TState}" />
    public abstract class ProjectionBase<TState> : IProjectionRuntime<TState>, IProjectionSinkHost<TState>
        where TState : new()
    {
        private readonly Lazy<Task> _start;
        private readonly IStreamLocator _streamLocator;
        private int _parallel;
        private ActionBlock<Tracked<IEvent>> _updateStateBlock;
        private IDisposable _liveStreamsConnection;
        private IDisposable _allStreamsSubscription;
        private readonly bool _isNullState = typeof(TState) == typeof(NullState);
        
        /// Represents a collection of projection sinks that process and manage projection states.
        /// Each sink is responsible for handling events and maintaining its own state of type TState.
        /// This property provides a mechanism to dynamically manage and iterate over multiple sinks.
        private readonly List<IProjectionSink<TState>> _sinks = [];

        /// <summary>
        /// Initializes a new instance of the <see cref="ProjectionBase{TState}"/> class.
        /// </summary>
        /// <param name="eventStore">Event store service</param>
        /// <param name="log">Log service</param>
        /// <param name="activeTimeline">Timeline service</param>
        /// <param name="streamLocator">Stream locator</param>
        public ProjectionBase(IEventStore<IAggregate> eventStore, ILog log, IActiveTimeline activeTimeline, IStreamLocator streamLocator)
        {
            EventStore = eventStore;
            Log = log;
            ActiveTimeline = activeTimeline;
            _streamLocator = streamLocator;
            CancellationSource = new RepeatableCancellationTokenSource();
            if (_isNullState) 
                return;
            
            _start = new Lazy<Task>(() => Task.Run(Start));
            var options = new DataflowOptions { RecommendedParallelismIfMultiThreaded = 1 };

            Build = new BuildFlow(options, this);

            StatusSubject.Where(s => s != Sleeping)
                .Subscribe(s => Log?.Trace($"[{Timeline}]{GetType().GetFriendlyName()}/{RuntimeHelpers.GetHashCode(this)}/ : {s.ToString()}"));
        }
        
        /// <inheritdoc />
        public IObservable<ProjectionStatus> Ready
        {
            get
            {
                if(_isNullState)
                    return Observable.Return(Listening);
                
                var unused = _start.Value;
                return StatusSubject.AsObservable()
                    .FirstAsync(s => s == Listening)
                    .Timeout(Configuration.Timeout);
            }
        }

        /// <inheritdoc />
        public Guid Guid { get; } = Guid.NewGuid();

        /// <inheritdoc/>
        public string Timeline
        {
            get => field ?? ActiveTimeline.Id;
            set;
        }

        /// <inheritdoc />
        public virtual Func<string, bool> StreamIdPredicate { get; set; } = s => true;

        /// <inheritdoc />
        public virtual Func<IStream, bool> Predicate { get; set; } = s => true;
        
        /// <inheritdoc />
        public TState State { get; protected set; } = new TState();

        /// <summary>
        /// Gets registered handlers ( State, Event ) -> State
        /// </summary>
        /// <value>
        /// Registered handlers ( State, Event ) -> State
        /// </value>
        public Dictionary<Type, Func<IEvent, TState, TState>> Handlers { get; } = new();

        /// <summary>
        /// Gets projection version state
        /// </summary>
        public ConcurrentDictionary<string, int> Versions { get; } = new();
        
        /// <summary>
        /// Gets projection cancellation token
        /// </summary>
        public CancellationToken CancellationToken => CancellationSource.Token;

        /// <summary>
        /// Gets event store 
        /// </summary>
        public IEventStore<IAggregate> EventStore { get; }
        
        /// <summary>
        /// Gets or sets gets log service 
        /// </summary>
        public ILog Log { get; set; }
        
        /// <summary>
        /// Gets projection timestamp
        /// </summary>
        public virtual Time Latest => Time.MaxValue;
        
        /// <summary>
        /// Gets build flow instance
        /// </summary>
        protected BuildFlow Build { get; }

        /// <summary>
        /// Gets current timeline
        /// </summary>
        protected IActiveTimeline ActiveTimeline { get; }

        /// <summary>
        /// Gets observable representing the projection status
        /// </summary>
        protected BehaviorSubject<ProjectionStatus> StatusSubject { get; } =
            new BehaviorSubject<ProjectionStatus>(Sleeping);

        /// <summary>
        /// Gets current status of the projection
        /// </summary>
        protected ProjectionStatus Status => StatusSubject.AsObservable().FirstAsync().Wait();

        /// <summary>
        /// Gets or sets the <see cref="ZES.Infrastructure.Alerts.InvalidateProjections"/> subscription
        /// </summary>
        protected LazySubscription InvalidateSubscription { get; set; } = new LazySubscription();

        /// <summary>
        /// Gets or sets the <see cref="ZES.Infrastructure.Alerts.ImmediateInvalidateProjections"/> subscription
        /// </summary>
        protected LazySubscription ImmediateInvalidateSubscription { get; set; } = new LazySubscription();
        
        /// <summary>
        /// Gets or sets gets the cancellation source for the  projection
        /// </summary>
        protected RepeatableCancellationTokenSource CancellationSource { get; set; }

        /// <summary>
        /// Projection message processor
        /// </summary>
        /// <param name="e">Message to process</param>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        public Task When(IEvent e)
        {
            if (CancellationSource.IsCancellationRequested || e == null)
                return Task.CompletedTask;

            var tracked = new Tracked<IEvent>(e, CancellationToken);
            Interlocked.Increment(ref _parallel);
            _updateStateBlock.Post(tracked);
            return tracked.Task;
        }

        /// <inheritdoc />
        public void Reset()
        {
            lock (State)
            {
                State = new TState();
            }
            foreach(var sink in _sinks)
                sink.Reset();
        }

        /// <summary>
        /// Cancel the projection
        /// </summary>
        public void Cancel()
        {
            StatusSubject.OnNext(Cancelling);
            CancellationSource.Cancel();
        }

        /// <inheritdoc />
        public virtual void Dispose()
        {
            _liveStreamsConnection?.Dispose();
            _allStreamsSubscription?.Dispose();
            Cancel();
            ClearSinks();
        }

        /// <inheritdoc />
        public async Task Restart()
        {
            var unused = _start.Value;
            
            Cancel();
            var status = StatusSubject.AsObservable().Timeout(Configuration.Timeout)
                .Catch<ProjectionStatus, TimeoutException>(x => Observable.Return(Failed));
            await status.FirstAsync(s => s is Sleeping or Failed);

            Rebuild();
        }
        
        /// <summary>
        /// Rebuild the projection 
        /// </summary>
        /// <returns>Completes when the projection has finished rebuilding</returns>
        protected virtual async Task Rebuild()
        {
            StatusSubject.OnNext(Building);
            _updateStateBlock = new ActionBlock<Tracked<IEvent>>(UpdateState, Configuration.DataflowOptions.ToDataflowBlockOptions(false)); 

            CancellationSource.Dispose();
            Versions.Clear();
            Reset();

            var dispatcher = new ProjectionDispatcher<TState>(Configuration.DataflowOptions, this, _sinks);

            CancellationToken.Register(async () =>
            {
                try
                {
                    // Log.Info($"Processed {Versions.Count} streams!");
                    if (!dispatcher.CompletionTask.IsFaulted)
                    {
                        if (!await dispatcher.SignalAndWaitForCompletionAsync().Timeout())
                            throw new TimeoutException();
                    }
                }
                catch (Exception e)
                {
                    Log?.Errors.Add(e);
                }
                
                StatusSubject.OnNext(Sleeping);
            });
            
            _liveStreamsConnection?.Dispose();

            var liveStreams = EventStore.Streams
                .TakeWhile(_ => !CancellationSource.IsCancellationRequested)
                .Where(s => s.Timeline == Timeline && !s.IsTemporary)
                .Where(Predicate)
                .Select(s => new Tracked<IStream>(s, CancellationToken));

            _liveStreamsConnection = liveStreams.Replay().Connect();

            var streams = await _streamLocator.ListStreams(Timeline);
            var buildStreams = streams.Where(s => !s.IsSaga && StreamIdPredicate(s.Key) && !s.IsTemporary)
                .Where(Predicate)
                .Select(s => new Tracked<IStream>(s, CancellationToken))
                .ToList();

            var allStreams = buildStreams.ToObservable().Concat(liveStreams);
            _allStreamsSubscription = allStreams.TakeWhile(_ => !CancellationSource.IsCancellationRequested).Subscribe(dispatcher.InputBlock.AsObserver());
            
            try
            {
                await Task.WhenAll(buildStreams.Select(s => s.Task)); 
                Log.Debug($"Finished rebuilding {typeof(TState).GetFriendlyName()}");

                if (!CancellationToken.IsCancellationRequested)
                    StatusSubject.OnNext(Listening);
            }
            catch (Exception e)
            {
                StatusSubject.OnNext(Failed);
                Log?.Errors.Add(e);
                CancellationSource.Cancel();
                await Rebuild();
            }
        }
        
        /// <summary>
        /// Starts or restarts the projection
        /// </summary>
        /// <returns>Completes when the projection has  been rebuilt</returns>
        protected async Task Start()
        {
            if (Status != Sleeping)
                return;

            InvalidateSubscription.Start();
            ImmediateInvalidateSubscription.Start();

            await Rebuild();
        }

        /// <summary>
        /// Register the mapping for the event of the type 
        /// </summary>
        /// <param name="when">(State, Event) -> State handler</param>
        /// <typeparam name="TEvent">Event type</typeparam>
        protected void Register<TEvent>(Func<TEvent, TState, TState> when)
            where TEvent : class
        {
            Handlers.Add(typeof(TEvent), (e, s) => when(e as TEvent, s));
        }

        /// <summary>
        /// Register the mapping for the event of the type 
        /// </summary>
        /// <param name="tEvent">Event type</param>
        /// <param name="when">(State, Event) -> State handler</param>
        protected void Register(Type tEvent, Func<IEvent, TState, TState> when)
        {
            Handlers.Add(tEvent, (m, s) => when(m as IEvent, s));
        }

        private void UpdateState(Tracked<IEvent> tracked)
        {
            if (tracked.Task.IsCompleted)
            {
                Interlocked.Decrement(ref _parallel);
                return;
            }

            var e = tracked.Value;
            
            // do not project the future events
            if (Handlers.TryGetValue(e.GetType(), out var handler) && e.Timestamp <= Latest)
            {
                State = handler(e, State);
                Log.Debug($"[{Timeline}]{GetType().GetFriendlyName()} <- {e.Stream}@{e.Version}");
            }

            Interlocked.Decrement(ref _parallel);
            tracked.Complete();
        }
        
        /// <summary>
        /// Build dataflow
        /// </summary>
        protected class BuildFlow : Dataflow<InvalidateProjections>
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="BuildFlow"/> class.
            /// </summary>
            /// <param name="dataflowOptions">Dataflow options</param>
            /// <param name="projection">Related projection</param>
            public BuildFlow(DataflowOptions dataflowOptions, ProjectionBase<TState> projection) 
                : base(dataflowOptions)
            {
                var actionBlock = new ActionBlock<InvalidateProjections>(
                    async e =>
                    {
                        await projection.Restart();
                    }, Configuration.DataflowOptions.ToDataflowBlockOptions(false)); 
               
                RegisterChild(actionBlock);
                InputBlock = actionBlock;
            }

            /// <inheritdoc />
            public override ITargetBlock<InvalidateProjections> InputBlock { get; }
        }

        /// <inheritdoc />
        public void AddSinks(IEnumerable<IProjectionSink<TState>> sinks)
        {
            if (sinks == null)
                return;
            
            _sinks.AddRange(sinks);
        }

        /// <inheritdoc />
        public void ClearSinks()
        {
            if (_sinks == null)
                return;
            
            foreach (var sink in _sinks)
                sink.Dispose();
            
            _sinks.Clear();
        }
    }
}
