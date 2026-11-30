using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Optimizely.Performance.SQL.Ado;
using Optimizely.Performance.SQL.Rewriting;

namespace Optimizely.Performance.SQL.Adapter
{
    /// <summary>
    /// Rewrites SqlClient commands through the provider's diagnostic listener, leaving the
    /// command object itself untouched.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the interception mechanism CMS 12 requires. A <see cref="DbCommand"/> decorator
    /// cannot be used: <c>Microsoft.Data.SqlClient.SqlCommand</c> is sealed, and CMS code casts
    /// the command back to it (for example when assigning
    /// <c>SqlDataAdapter.SelectCommand</c>), so any wrapper fails with an
    /// <see cref="InvalidCastException"/> during startup.
    /// </para>
    /// <para>
    /// SqlClient raises <c>WriteCommandBefore</c> on a diagnostic listener named
    /// <c>SqlClientDiagnosticListener</c>, with the live command in the payload. Mutating
    /// <c>CommandText</c> there changes what executes, and the command remains a real
    /// <c>SqlCommand</c>. <c>WriteCommandAfter</c> and <c>WriteCommandError</c> restore the
    /// original text, because EPiServer reuses command objects and reads the text back.
    /// </para>
    /// <para>
    /// The adapter never references a SqlClient assembly; the payload is reached through its
    /// <c>Command</c> property as <see cref="DbCommand"/>. That is what keeps it
    /// version-agnostic across both <c>Microsoft.Data.SqlClient</c> and the older
    /// <c>System.Data.SqlClient</c>, which uses the same listener name and event naming.
    /// </para>
    /// </remarks>
    public sealed class SqlClientDiagnosticsInterceptor
        : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object>>, IHostedService, IDisposable
    {
        private const string ListenerName = "SqlClientDiagnosticListener";
        private const string BeforeSuffix = ".WriteCommandBefore";
        private const string AfterSuffix = ".WriteCommandAfter";
        private const string ErrorSuffix = ".WriteCommandError";

        private static readonly ConditionalWeakTable<DbCommand, RewriteScope> Active =
            new ConditionalWeakTable<DbCommand, RewriteScope>();

        private static readonly ConcurrentDictionary<Type, PropertyInfo> CommandProperties =
            new ConcurrentDictionary<Type, PropertyInfo>();

        /// <summary>
        /// Set while this interceptor is evaluating a command. The capability probe issues its
        /// own commands through the same connection, which would otherwise re-enter the
        /// listener and recurse until the process dies.
        /// </summary>
        [ThreadStatic]
        private static bool _evaluating;

        private readonly RewriteContext _context;
        private readonly List<IDisposable> _subscriptions = new List<IDisposable>();
        private readonly ConcurrentQueue<string> _recent = new ConcurrentQueue<string>();

        private IDisposable _allListeners;
        private long _commandsSeen;
        private long _rewritesApplied;

        public SqlClientDiagnosticsInterceptor(RewriteContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        /// <summary>True once a SqlClient diagnostic listener has been observed.</summary>
        public bool IsAttached { get; private set; }

        /// <summary>Commands whose text was inspected since startup.</summary>
        public long CommandsSeen => Interlocked.Read(ref _commandsSeen);

        /// <summary>Commands whose text was actually replaced since startup.</summary>
        public long RewritesApplied => Interlocked.Read(ref _rewritesApplied);

        /// <summary>Most recent command text that looked like the target family; diagnostics only.</summary>
        public string LastTargetText { get; private set; }

        /// <summary>Fingerprint of <see cref="LastTargetText"/>; diagnostics only.</summary>
        public string LastTargetFingerprint { get; private set; }

        /// <summary>Heads of the most recently observed commands, newest last; diagnostics only.</summary>
        public string[] RecentCommands
        {
            get { return _recent.ToArray(); }
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // AllListeners replays listeners that already exist, so ordering does not matter.
            if (_allListeners == null)
            {
                _allListeners = DiagnosticListener.AllListeners.Subscribe(this);
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Dispose();
            return Task.CompletedTask;
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener == null || !string.Equals(listener.Name, ListenerName, StringComparison.Ordinal))
            {
                return;
            }

            // SqlCommand, SqlConnection and SqlTransaction each own a listener instance, all
            // with this name. Keep a subscription per instance rather than replacing the last.
            lock (_subscriptions)
            {
                _subscriptions.Add(listener.Subscribe(this));
                IsAttached = true;
            }
        }

        public void OnNext(KeyValuePair<string, object> value)
        {
            var name = value.Key;
            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            if (name.EndsWith(BeforeSuffix, StringComparison.Ordinal))
            {
                TryRewrite(value.Value);
                return;
            }

            if (name.EndsWith(AfterSuffix, StringComparison.Ordinal)
                || name.EndsWith(ErrorSuffix, StringComparison.Ordinal))
            {
                Restore(value.Value);
            }
        }

        private void TryRewrite(object payload)
        {
            if (_evaluating)
            {
                return;
            }

            _evaluating = true;

            try
            {
                var command = GetCommand(payload);
                if (command == null || _context.IsInert)
                {
                    return;
                }

                Interlocked.Increment(ref _commandsSeen);

                var text = command.CommandText;
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }

                // Diagnostics: remember the last statement from the family we are targeting so
                // a host can compare its fingerprint with the approved configuration.
                if (text.IndexOf("DelayedScopes", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    LastTargetText = text;
                    LastTargetFingerprint = Fingerprinting.SqlFingerprint.Compute(text);
                }

                // Diagnostics: remember recent command shapes so a host can see whether the
                // statement it cares about is emitted client-side or runs inside a procedure.
                var head = text.Length > 120 ? text.Substring(0, 120) : text;
                _recent.Enqueue(command.CommandType + "|" + head.Replace("\r", " ").Replace("\n", " "));
                while (_recent.Count > 12)
                {
                    _recent.TryDequeue(out _);
                }

                var capabilities = _context.Options.ProbeDatabaseCapabilities
                    ? _context.CapabilityProvider.GetCapabilities(command.Connection)
                    : DatabaseCapabilities.Unknown;

                // A stored-procedure call carries only the procedure name. The statements
                // inside it are server-side and invisible here; redirect the call instead.
                var result = command.CommandType == CommandType.StoredProcedure
                    ? _context.Registry.ResolveProcedure(command.CommandText, capabilities)
                    : _context.Registry.Resolve(text, command.Parameters, capabilities);
                if (!result.ShouldReplace)
                {
                    return;
                }

                Active.Remove(command);
                Active.Add(command, RewriteScope.Apply(command, result));
                Interlocked.Increment(ref _rewritesApplied);
            }
            catch
            {
                // Fail open: an unrewritten query is slow, a failed query is an outage.
            }
            finally
            {
                _evaluating = false;
            }
        }

        private static void Restore(object payload)
        {
            try
            {
                var command = GetCommand(payload);
                if (command == null)
                {
                    return;
                }

                if (Active.TryGetValue(command, out var scope))
                {
                    scope.Dispose();
                    Active.Remove(command);
                }
            }
            catch
            {
                // Restoring is best-effort; the next execution re-evaluates the text.
            }
        }

        private static DbCommand GetCommand(object payload)
        {
            if (payload == null)
            {
                return null;
            }

            var type = payload.GetType();
            var property = CommandProperties.GetOrAdd(
                type,
                t => t.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance));

            return property?.GetValue(payload) as DbCommand;
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            lock (_subscriptions)
            {
                foreach (var subscription in _subscriptions)
                {
                    subscription?.Dispose();
                }

                _subscriptions.Clear();
            }

            _allListeners?.Dispose();
            _allListeners = null;
            IsAttached = false;
        }
    }
}
