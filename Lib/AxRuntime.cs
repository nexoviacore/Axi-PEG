using System;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using Microsoft.Extensions.Configuration;

namespace AxPeg.Lib
{
    /// <summary>
    /// Stand-in for the Axpert Gen_id and timestamp helpers.
    /// Gen_id: when "AxPeg:GenIdSql" is configured (the SQL the Axpert runtime uses to
    /// issue ids), that SQL is run on the open connection. Otherwise a time-based
    /// 15-digit id is issued. The fallback has no parity evidence and must be replaced
    /// with the Axpert sequence before cutover.
    /// </summary>
    public sealed class AxRuntime : IAxRuntime
    {
        private static long _lastId;
        private readonly IStoreDataRepository _repository;
        private readonly string? _genIdSql;

        public AxRuntime(IStoreDataRepository repository, IConfiguration configuration)
        {
            _repository = repository;
            _genIdSql = configuration["AxPeg:GenIdSql"];
        }

        public async Task<string> GenerateIdAsync()
        {
            if (!string.IsNullOrWhiteSpace(_genIdSql))
            {
                DataTable table = await _repository.ExecuteQueryAsync(_genIdSql);
                if (table.Rows.Count > 0 && table.Rows[0][0] != DBNull.Value)
                {
                    return Convert.ToString(table.Rows[0][0], CultureInfo.InvariantCulture) ?? string.Empty;
                }
            }

            long candidate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 100;
            long id;
            long last;
            do
            {
                last = Interlocked.Read(ref _lastId);
                id = Math.Max(candidate, last + 1);
            }
            while (Interlocked.CompareExchange(ref _lastId, id, last) != last);

            return id.ToString(CultureInfo.InvariantCulture);
        }

        public string GetDateTimeStampString() =>
            DateTime.Now.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
    }
}
