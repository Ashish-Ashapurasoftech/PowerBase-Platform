using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace PowerBase.Infrastructure.Persistence;

public class ControlConnectionFactory : IControlConnectionFactory
{
    private readonly string _connectionString;

    public ControlConnectionFactory(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("DefaultConnection string is not configured.");
    }

    public string ConnectionString => _connectionString;
    public SqlConnection Create()
    {
        PowerBase.Application.Common.Caching.CacheRequestStats.ControlConnection();
        // A Quickbase-compatible API request runs with no command timeout (SqlTimeoutScope); everything else keeps the default.
        if (PowerBase.Application.Common.SqlTimeoutScope.CommandTimeoutSeconds is { } seconds)
            return new(new SqlConnectionStringBuilder(_connectionString) { CommandTimeout = seconds }.ConnectionString);
        return new(_connectionString);
    }
}
