using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// Answers reads that can be too long for one answer. It keeps the rows of the latest read until the caller has them all,
    /// so every answer is of the same moment. One instance serves one run, whose operations come one at a time.
    /// </summary>
    internal sealed class PagedRead(string requestInvalid, string rowTooLarge)
    {
        /// <summary>The most JSON in one answer, unless a single row is larger.</summary>
        private const int AnswerBytes = 512 * 1024;

        /// <summary>The largest row that fits in an answer.</summary>
        private const int MaximumRowBytes = 960 * 1024;

        private (string Read, IReadOnlyList<string> Rows)? _latest;

        /// <param name="request">The request; everything but its <c>Skip</c> must be as it was in the read that this continues.</param>
        public async Task<ServiceOperationAnswer> AnswerAsync<T>(
            string operation, object request, int skip, Func<Task<IEnumerable<T>>> read)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(WorkerServiceJson.Write(request).GetRawText())!.AsObject();
            node.Remove("skip");
            var key = operation + " " + node.ToJsonString();
            if (skip == 0)
                _latest = (key, (await read().ConfigureAwait(false)).Select(r => WorkerServiceJson.Write(r).GetRawText()).ToList());
            else if (_latest?.Read != key || skip > _latest.Value.Rows.Count)
                return ServiceOperationAnswer.Failed(requestInvalid);

            var rows = _latest!.Value.Rows;
            var taken = new List<string>();
            var total = 0;
            foreach (var row in rows.Skip(skip))
            {
                var bytes = Encoding.UTF8.GetByteCount(row);
                if (bytes > MaximumRowBytes) return ServiceOperationAnswer.Failed(rowTooLarge);
                if (taken.Count > 0 && total + bytes > AnswerBytes) break;
                taken.Add(row);
                total += bytes + 1;
            }
            var more = rows.Count > skip + taken.Count;
            if (!more) _latest = null;
            return ServiceOperationAnswer.Succeeded($$"""{"rows":[{{string.Join(',', taken)}}],"more":{{(more ? "true" : "false")}}}""");
        }
    }
}
