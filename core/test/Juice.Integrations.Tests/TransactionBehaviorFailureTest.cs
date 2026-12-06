using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Juice.Domain.Events;
using Juice.EF;
using Juice.EF.Extensions;
using Juice.MediatR;
using Juice.MediatR.Behaviors;
using Juice.Messaging;
using Juice.Messaging.Outbox;
using Juice.Messaging.Outbox.EF;
using Juice.Messaging.Policies;
using Juice.XUnit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Juice.Integrations.Tests
{
    /// <summary>
    /// A command that fails leaves nothing for the next command in its scope to save or publish (#126), and a retrying execution
    /// strategy never replays <see cref="TransactionBehavior{TRequest, TResponse, TContext}"/>'s work after its first save (#127).
    /// Real SQLite; the failures are thrown by a save interceptor, the n-th save of the context.
    /// </summary>
    [InitializeMessageContext]
    public class TransactionBehaviorFailureTest : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _provider;
        private readonly FailingSaves _saves = new();

        public TransactionBehaviorFailureTest()
        {
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
            _provider = BuildServices();

            using var scope = _provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<NoteContext>().Database.EnsureCreated();
        }

        public void Dispose()
        {
            _provider.Dispose();
            _connection.Dispose();
        }

        private List<object> Events => _provider.GetRequiredService<Recorder>().Events;

        // The behavior's first save is the context's save #1, the outbox save #2 (no handler changes entities).
        private const int FirstSave = 1;
        private const int OutboxSave = 2;

        [Theory(DisplayName = "The next command in the scope saves and publishes only its own work after one fails")]
        [InlineData(FirstSave)]
        [InlineData(OutboxSave)]
        public async Task Failed_command_leaves_nothing_for_the_next_Async(int failingSave)
        {
            using var scope = _provider.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

            _saves.Fail(failingSave, () => new InvalidOperationException("save failed"));
            var failing = new AddNote(Guid.NewGuid());
            var send = async () => await mediator.Send(failing);
            await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("save failed");

            _saves.Reset();
            Events.Clear();
            var next = new AddNote(Guid.NewGuid());
            await mediator.Send(next);

            (await NoteIdsAsync()).Should().Equal(next.Id);
            (await OutboxEventIdsAsync()).Should().Equal(next.EventId);
            var committed = Events.OfType<TransactionCommitted>().Should().ContainSingle().Subject;
            Events.OfType<AuditEvent<Note>>().Should().ContainSingle()
                .Which.TransactionId.Should().Be(committed.TransactionId);
        }

        [Fact(DisplayName = "The next command in the scope saves only its own work after a handler fails")]
        public async Task Failed_handler_leaves_nothing_for_the_next_Async()
        {
            using var scope = _provider.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

            var send = async () => await mediator.Send(new AddNote(Guid.NewGuid(), FailInHandler: true));
            await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler failed");

            var next = new AddNote(Guid.NewGuid());
            await mediator.Send(next);

            (await NoteIdsAsync()).Should().Equal(next.Id);
            (await OutboxEventIdsAsync()).Should().Equal(next.EventId);
            Events.OfType<AuditEvent<Note>>().Should().ContainSingle();
        }

        [Fact(DisplayName = "A transient failure of the first save is retried, and the command is saved and audited once")]
        public async Task Transient_first_save_is_retried_Async()
        {
            using var scope = _provider.CreateScope();
            _saves.Fail(FirstSave, () => new TransientFailure());
            var command = new AddNote(Guid.NewGuid());

            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(command);

            _saves.Calls.Should().Be(3, "the first save failed and was tried again, then the outbox was saved");
            (await NoteIdsAsync()).Should().Equal(command.Id);
            (await OutboxEventIdsAsync()).Should().Equal(command.EventId);
            var audit = Events.OfType<AuditEvent<Note>>().Should().ContainSingle().Subject;
            audit.TransactionId.Should().Be(Events.OfType<TransactionCommitted>().Single().TransactionId);
            audit.ContextType.Should().Be(typeof(NoteContext));
        }

        [Fact(DisplayName = "A transient failure after the first save is not retried, nothing is saved, and the command can be sent again")]
        public async Task Transient_failure_after_the_first_save_is_not_retried_Async()
        {
            using var scope = _provider.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            _saves.Fail(OutboxSave, () => new TransientFailure());
            var command = new AddNote(Guid.NewGuid());

            var send = async () => await mediator.Send(command);

            await send.Should().ThrowAsync<TransientFailure>();
            _saves.Calls.Should().Be(OutboxSave, "a replay would save none of the command's changes and still commit");
            (await NoteIdsAsync()).Should().BeEmpty();
            (await OutboxEventIdsAsync()).Should().BeEmpty();
            Events.OfType<TransactionCommitted>().Should().BeEmpty();

            _saves.Reset();
            await mediator.Send(command);

            (await NoteIdsAsync()).Should().Equal(command.Id);
            (await OutboxEventIdsAsync()).Should().Equal(command.EventId);
        }

        // A retrying execution strategy refuses a transaction the handler began, so these use the default one.
        [Fact(DisplayName = "A handler that begins the transaction and fails leaves it closed, and the next command commits normally")]
        public async Task Handler_begun_transaction_is_rolled_back_when_the_handler_fails_Async()
        {
            using var provider = BuildServices(retrying: false);
            var events = provider.GetRequiredService<Recorder>().Events;
            using var scope = provider.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            var context = scope.ServiceProvider.GetRequiredService<NoteContext>();

            var send = async () => await mediator.Send(new AddNote(Guid.NewGuid(), FailInHandler: true, BeginInHandler: true));
            await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler failed");

            context.Database.CurrentTransaction.Should().BeNull();
            (await NoteIdsAsync()).Should().BeEmpty("what the handler saved in its transaction is rolled back");
            (await OutboxEventIdsAsync()).Should().BeEmpty();
            events.Should().BeEmpty();

            var next = new AddNote(Guid.NewGuid());
            await mediator.Send(next);

            context.Database.CurrentTransaction.Should().BeNull();
            (await NoteIdsAsync()).Should().Equal(next.Id);
            (await OutboxEventIdsAsync()).Should().Equal(next.EventId);
            events.OfType<TransactionCommitted>().Should().ContainSingle();
            events.OfType<AuditEvent<Note>>().Should().ContainSingle();
        }

        [Fact(DisplayName = "A handler that begins the transaction and succeeds still commits through the behavior")]
        public async Task Handler_begun_transaction_is_committed_by_the_behavior_Async()
        {
            using var provider = BuildServices(retrying: false);
            var events = provider.GetRequiredService<Recorder>().Events;
            using var scope = provider.CreateScope();
            var command = new AddNote(Guid.NewGuid(), BeginInHandler: true);

            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(command);

            (await NoteIdsAsync()).Should().Equal(command.Id);
            (await OutboxEventIdsAsync()).Should().Equal(command.EventId);
            events.OfType<TransactionCommitted>().Should().ContainSingle();
        }

        [Theory(DisplayName = "A retrying strategy refusing the handler's transaction is reported with the command and issue, and the next command commits")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Retrying_strategy_refusing_handler_transaction_is_explained_Async(bool query)
        {
            using var scope = _provider.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

            var send = async () => await mediator.Send(new BeginNote(Guid.NewGuid(), Query: query));
            var error = (await send.Should().ThrowAsync<InvalidOperationException>()).Which;
            error.Message.Should().Contain("#147").And.Contain(nameof(BeginNote));
            error.InnerException!.Message.Should().Contain("user-initiated transactions");

            var next = new AddNote(Guid.NewGuid());
            await mediator.Send(next);

            (await NoteIdsAsync()).Should().Equal(next.Id);
        }

        [Fact(DisplayName = "A handler that begins the transaction and queries commits under the default strategy")]
        public async Task Handler_transaction_with_a_query_commits_without_retry_Async()
        {
            using var provider = BuildServices(retrying: false);
            using var scope = provider.CreateScope();
            var command = new BeginNote(Guid.NewGuid());

            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(command);

            (await NoteIdsAsync()).Should().Equal(command.Id);
        }

        [Fact(DisplayName = "An unrelated error from a handler that began a transaction is rethrown as is under a retrying strategy")]
        public async Task Unrelated_error_is_not_relabelled_Async()
        {
            using var scope = _provider.CreateScope();
            var failure = new InvalidOperationException("unrelated");

            var send = async () => await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new BeginNote(Guid.NewGuid(), failure));

            (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        }

        [Theory(DisplayName = "A nested command that fails does not roll back its caller")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Failed_nested_command_does_not_roll_back_the_caller_Async(bool beginInHandler)
        {
            using var provider = BuildServices(retrying: false);
            var events = provider.GetRequiredService<Recorder>().Events;
            using var scope = provider.CreateScope();
            var command = new AddNestedNote(Guid.NewGuid(), beginInHandler);

            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(command);

            (await NoteIdsAsync()).Should().Equal(command.Id);
            events.OfType<TransactionCommitted>().Should().ContainSingle();
        }

        private async Task<List<Guid>> NoteIdsAsync()
        {
            using var scope = _provider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<NoteContext>().Notes.Select(n => n.Id).ToListAsync();
        }

        private async Task<List<Guid>> OutboxEventIdsAsync()
        {
            using var scope = _provider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<NoteContext>().Outbox.Select(e => e.EventId).ToListAsync();
        }

        private ServiceProvider BuildServices(bool retrying = true)
        {
            var services = new ServiceCollection();
            services.AddLogging();

            var options = new DbContextOptionsBuilder<NoteContext>()
                .UseSqlite(_connection, o =>
                {
                    if (retrying) { o.ExecutionStrategy(d => new RetryOnTransient(d)); }
                })
                .AddInterceptors(_saves)
                .Options;
            services.AddScoped(sp => new NoteContext(sp, options));

            services.AddMessaging().AddOutbox();
            services.AddSingleton<IMessagePublishingPolicy>(new FixedRoutePolicy());
            services.AddSingleton<Recorder>();

            services.AddMediatR(cfg => cfg.AddOpenBehavior(typeof(NoteTransactionBehavior<,>)));
            services.AddTransient<IRequestHandler<AddNote, Guid>, AddNoteHandler>();
            services.AddTransient<IRequestHandler<AddNestedNote, Guid>, AddNestedNoteHandler>();
            services.AddTransient<IRequestHandler<BeginNote, Guid>, BeginNoteHandler>();
            services.AddTransient<IRequestHandler<FailingNote, Guid>, FailingNoteHandler>();
            services.AddTransient<INotificationHandler<AuditEvent<Note>>, RecordingHandler>();
            services.AddTransient<INotificationHandler<TransactionCommitted>, RecordingHandler>();

            return services.BuildServiceProvider();
        }

        public class Note
        {
            private Note() { }
            public Note(Guid id) => Id = id;
            public Guid Id { get; private set; }
        }

        public class NoteContext : DbContextBase, IOutboxContext
        {
            public NoteContext(IServiceProvider serviceProvider, DbContextOptions<NoteContext> options)
                : base(options)
            {
                ConfigureServices(serviceProvider);
            }

            public DbSet<Note> Notes { get; set; } = default!;
            public DbSet<OutboxEvent> Outbox { get; set; } = default!;
            public DbSet<OutboxDelivery> OutboxDeliveries { get; set; } = default!;

            protected override void ConfigureModel(ModelBuilder modelBuilder)
            {
                modelBuilder.Entity<Note>(entity =>
                {
                    entity.HasKey(n => n.Id);
                    entity.IsAuditable();
                });
                this.ConfigureOutbox(modelBuilder);
            }
        }

        public interface INoteCommand { }

        public record AddNote(Guid Id, bool FailInHandler = false, bool BeginInHandler = false) : MessageBase, IRequest<Guid>, INoteCommand
        {
            public Guid EventId { get; } = Guid.NewGuid();
        }

        /// <summary>Adds a note, then sends <see cref="FailingNote"/> and carries on when it fails.</summary>
        public record AddNestedNote(Guid Id, bool BeginInHandler) : MessageBase, IRequest<Guid>, INoteCommand;

        /// <summary>Begins the transaction in the handler, then queries unless <paramref name="Query"/> is false (so the behavior's own strategy refuses it), or throws <paramref name="Failure"/>.</summary>
        public record BeginNote(Guid Id, Exception? Failure = null, bool Query = true) : MessageBase, IRequest<Guid>, INoteCommand;

        public record FailingNote : MessageBase, IRequest<Guid>, INoteCommand;

        public class AddNestedNoteHandler : IRequestHandler<AddNestedNote, Guid>
        {
            private readonly NoteContext _context;
            private readonly IMediator _mediator;

            public AddNestedNoteHandler(NoteContext context, IMediator mediator)
            {
                _context = context;
                _mediator = mediator;
            }

            public async ValueTask<Guid> Handle(AddNestedNote request, CancellationToken cancellationToken)
            {
                if (request.BeginInHandler)
                {
                    await _context.Database.BeginTransactionAsync(cancellationToken);
                }
                _context.Notes.Add(new Note(request.Id));
                if (request.BeginInHandler)
                {
                    // Saved in the caller's transaction: if the nested failure rolled it back, the note would be lost.
                    await _context.SaveChangesAsync(cancellationToken);
                }
                try
                {
                    await _mediator.Send(new FailingNote(), cancellationToken);
                }
                catch (InvalidOperationException)
                {
                    // The caller handles the nested failure and goes on.
                }
                return request.Id;
            }
        }

        public class BeginNoteHandler(NoteContext context) : IRequestHandler<BeginNote, Guid>
        {
            public async ValueTask<Guid> Handle(BeginNote request, CancellationToken cancellationToken)
            {
                await context.Database.BeginTransactionAsync(cancellationToken);
                if (request.Failure != null)
                {
                    throw request.Failure;
                }
                context.Notes.Add(new Note(request.Id));
                if (request.Query)
                {
                    await context.Notes.CountAsync(cancellationToken);
                }
                return request.Id;
            }
        }

        public class FailingNoteHandler : IRequestHandler<FailingNote, Guid>
        {
            public ValueTask<Guid> Handle(FailingNote request, CancellationToken cancellationToken)
                => throw new InvalidOperationException("nested failed");
        }

        public record NoteAdded : IntegrationEvent
        {
            public Guid NoteId { get; init; }
        }

        public class NoteTransactionBehavior<TRequest, TResponse>
            : TransactionBehavior<TRequest, TResponse, NoteContext>
            where TRequest : IRequest<TResponse>, INoteCommand
        {
            public NoteTransactionBehavior(NoteContext dbContext, IOutboxService<NoteContext> outboxService,
                IMediator mediator, ILogger<NoteTransactionBehavior<TRequest, TResponse>> logger)
                : base(dbContext, outboxService, mediator, logger)
            {
            }
        }

        public class AddNoteHandler : IRequestHandler<AddNote, Guid>
        {
            private readonly NoteContext _context;
            private readonly IOutboxService<NoteContext> _outbox;

            public AddNoteHandler(NoteContext context, IOutboxService<NoteContext> outbox)
            {
                _context = context;
                _outbox = outbox;
            }

            public async ValueTask<Guid> Handle(AddNote request, CancellationToken cancellationToken)
            {
                if (request.BeginInHandler)
                {
                    await _context.Database.BeginTransactionAsync(cancellationToken);
                }
                _context.Notes.Add(new Note(request.Id));
                await _outbox.AddEventAsync(new NoteAdded { MessageId = request.EventId, NoteId = request.Id });
                if (request.FailInHandler)
                {
                    if (request.BeginInHandler)
                    {
                        // A statement that ran in the handler's transaction: only a rollback undoes it.
                        await _context.SaveChangesAsync(cancellationToken);
                    }
                    throw new InvalidOperationException("handler failed");
                }
                return request.Id;
            }
        }

        public class RecordingHandler : INotificationHandler<AuditEvent<Note>>, INotificationHandler<TransactionCommitted>
        {
            private readonly Recorder _recorder;
            public RecordingHandler(Recorder recorder) => _recorder = recorder;

            public ValueTask Handle(AuditEvent<Note> notification, CancellationToken cancellationToken = default)
            {
                _recorder.Events.Add(notification);
                return ValueTask.CompletedTask;
            }

            public ValueTask Handle(TransactionCommitted notification, CancellationToken cancellationToken = default)
            {
                _recorder.Events.Add(notification);
                return ValueTask.CompletedTask;
            }
        }

        public class Recorder
        {
            public List<object> Events { get; } = [];
        }

        /// <summary>Counts the saves of the context and fails the configured one.</summary>
        private sealed class FailingSaves : SaveChangesInterceptor
        {
            private int _failOn;
            private Func<Exception>? _failure;

            public int Calls { get; private set; }

            public void Fail(int call, Func<Exception> failure)
            {
                Calls = 0;
                _failOn = call;
                _failure = failure;
            }

            public void Reset()
            {
                Calls = 0;
                _failure = null;
            }

            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
                InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                Calls++;
                if (_failure != null && Calls == _failOn)
                {
                    throw _failure();
                }
                return ValueTask.FromResult(result);
            }
        }

        private sealed class TransientFailure() : Exception("transient");

        private sealed class RetryOnTransient(ExecutionStrategyDependencies dependencies) : ExecutionStrategy(dependencies, 3, TimeSpan.Zero)
        {
            protected override bool ShouldRetryOn(Exception exception) => exception is TransientFailure;
        }

        private sealed class FixedRoutePolicy : IMessagePublishingPolicy
        {
            public ValueTask<IReadOnlyCollection<PublishRoute>> ResolveAsync(PolicyResolveContext context)
            {
                IReadOnlyCollection<PublishRoute> routes = [new PublishRoute("rabbitmq", "x.notes")];
                return ValueTask.FromResult(routes);
            }
        }
    }
}
