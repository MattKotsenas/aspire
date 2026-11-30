// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.ExceptionServices;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting.Tests.Utils;

internal sealed class TestProcessRunner : IProcessRunner
{
    private readonly object _lock = new();
    private readonly Queue<IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>>> _scripts = [];
    private readonly List<ProcessCommand> _commands = [];
    private readonly List<TestProcessExecution> _executions = [];

    public IReadOnlyList<TestProcessExecution> Executions
    {
        get
        {
            lock (_lock)
            {
                return [.. _executions];
            }
        }
    }

    public IReadOnlyList<ProcessCommand> Commands
    {
        get
        {
            lock (_lock)
            {
                return [.. _commands];
            }
        }
    }

    public void Enqueue(IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>> script)
    {
        lock (_lock)
        {
            _scripts.Enqueue(script);
        }
    }

    public ProcessExecution CreateExecution(ProcessCommand command, ProcessInputMode inputMode = ProcessInputMode.Closed)
        => ProcessExecution.Create(inputMode, execution => new DeferredExecution(this, command, execution));

    // Select only on the first move. Forward reads and disposal separately so the consuming
    // pipeline can retain both failures; an await-foreach iterator's finally would mask a read failure.
    private sealed class DeferredExecution(TestProcessRunner owner, ProcessCommand command, ProcessExecution execution)
        : IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>>, IAsyncEnumerator<ProcessEvent<ReadOnlyMemory<byte>>>
    {
        private CancellationToken _cancellationToken;
        private IAsyncEnumerator<ProcessEvent<ReadOnlyMemory<byte>>>? _enumerator;
        private CancellationTokenSource? _inputStop;
        private Task? _input;

        public ProcessEvent<ReadOnlyMemory<byte>> Current => _enumerator!.Current;

        // ProcessExecution owns the single-use claim, so this is acquired only once.
        public IAsyncEnumerator<ProcessEvent<ReadOnlyMemory<byte>>> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            _cancellationToken = cancellationToken;
            return this;
        }

        public async ValueTask<bool> MoveNextAsync()
        {
            if (_enumerator is null)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                lock (owner._lock)
                {
                    var script = owner._scripts.Dequeue();
                    owner._commands.Add(command);
                    var recorded = new TestProcessExecution(command, execution.InputMode);
                    owner._executions.Add(recorded);
                    _inputStop = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
                    _input = CaptureInputAsync(recorded, _inputStop.Token);
                    _enumerator = script.GetAsyncEnumerator(_cancellationToken);
                }
            }

            var next = await _enumerator.MoveNextAsync();
            if (!next)
            {
                await StopInputAsync();
            }

            return next;
        }

        private async Task CaptureInputAsync(TestProcessExecution recorded, CancellationToken cancellationToken)
        {
            if (execution.InputMode == ProcessInputMode.Inherit)
            {
                execution.CompleteStandardInput(cancellationToken: CancellationToken.None);
                return;
            }
            using var captured = new MemoryStream();
            try
            {
                await execution.WriteStandardInputAsync(captured, cancellationToken, cancellationToken);
            }
            finally
            {
                recorded.Input = captured.ToArray();
            }
        }

        private async Task StopInputAsync()
        {
            if (_inputStop is not null)
            {
                execution.StopInput();
                _inputStop.Cancel();
                await _input!;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Exception? cleanupFailure = null;
            try
            {
                if (_enumerator is not null)
                {
                    await _enumerator.DisposeAsync();
                }
            }
            catch (Exception exception)
            {
                cleanupFailure = exception;
            }

            try
            {
                // Settle the independent input pump without masking script cleanup failures.
                await StopInputAsync();
            }
            catch (Exception inputFailure) when (cleanupFailure is not null)
            {
                throw new AggregateException(cleanupFailure, inputFailure);
            }
            finally
            {
                _inputStop?.Dispose();
                _inputStop = null;
            }

            if (cleanupFailure is not null)
            {
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }
}

internal sealed record TestProcessExecution(ProcessCommand Command, ProcessInputMode InputMode)
{
    public byte[] Input { get; set; } = [];
}
