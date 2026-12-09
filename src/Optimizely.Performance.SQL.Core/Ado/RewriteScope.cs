using System;
using System.Collections.Generic;
using System.Data.Common;
using Optimizely.Performance.SQL.Rewriting;

namespace Optimizely.Performance.SQL.Ado
{
    /// <summary>
    /// Applies a resolved rewrite to a command for the duration of one execution and
    /// reverses it on dispose, including any parameters the variant made redundant.
    /// </summary>
    /// <remarks>
    /// Shared by both interception mechanisms: the ADO.NET command decorator (hosts that
    /// resolve their connections through a provider factory with no provider-type casts) and
    /// the SqlClient diagnostic listener (which must leave the command object itself alone,
    /// because CMS code casts it to <c>SqlCommand</c>).
    /// </remarks>
    public sealed class RewriteScope : IDisposable
    {
        /// <summary>A scope that changed nothing; disposing it is a no-op.</summary>
        public static readonly RewriteScope None = new RewriteScope(null, null, null);

        private readonly DbCommand _command;
        private readonly string _originalText;
        private readonly List<KeyValuePair<int, DbParameter>> _removed;

        private RewriteScope(DbCommand command, string originalText, List<KeyValuePair<int, DbParameter>> removed)
        {
            _command = command;
            _originalText = originalText;
            _removed = removed;
        }

        /// <summary>True when this scope actually changed the command.</summary>
        public bool IsApplied
        {
            get { return _command != null; }
        }

        /// <summary>Swaps in the replacement text and removes parameters it no longer declares.</summary>
        public static RewriteScope Apply(DbCommand command, RewriteResult result)
        {
            if (command == null || result == null || !result.ShouldReplace)
            {
                return None;
            }

            var originalText = command.CommandText;
            var removed = RemoveDroppedParameters(command, result.DroppedParameters);

            command.CommandText = result.Sql;

            return new RewriteScope(command, originalText, removed);
        }

        /// <summary>
        /// Strips parameters the replacement no longer declares. SQL Server rejects a
        /// batch supplied with parameters it does not reference, so a variant that
        /// removes a predicate must also remove that predicate's parameter.
        /// </summary>
        private static List<KeyValuePair<int, DbParameter>> RemoveDroppedParameters(
            DbCommand command,
            string[] dropped)
        {
            if (dropped == null || dropped.Length == 0 || command.Parameters.Count == 0)
            {
                return null;
            }

            List<KeyValuePair<int, DbParameter>> removed = null;

            foreach (var name in dropped)
            {
                for (var i = command.Parameters.Count - 1; i >= 0; i--)
                {
                    var parameter = command.Parameters[i];

                    if (parameter == null || !NameMatches(parameter.ParameterName, name))
                    {
                        continue;
                    }

                    removed ??= new List<KeyValuePair<int, DbParameter>>();
                    removed.Add(new KeyValuePair<int, DbParameter>(i, parameter));
                    command.Parameters.RemoveAt(i);
                }
            }

            return removed;
        }

        private static bool NameMatches(string actual, string expected)
        {
            return string.Equals(Strip(actual), Strip(expected), StringComparison.OrdinalIgnoreCase);
        }

        private static string Strip(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return string.Empty;
            }

            var first = name[0];
            return first == '@' || first == ':' || first == '?' ? name.Substring(1) : name;
        }

        public void Dispose()
        {
            if (_command == null)
            {
                return;
            }

            _command.CommandText = _originalText;

            if (_removed == null)
            {
                return;
            }

            // Re-insert ascending by original index so every parameter lands back where it started.
            for (var i = _removed.Count - 1; i >= 0; i--)
            {
                var entry = _removed[i];
                var index = Math.Min(entry.Key, _command.Parameters.Count);
                _command.Parameters.Insert(index, entry.Value);
            }
        }
    }
}
