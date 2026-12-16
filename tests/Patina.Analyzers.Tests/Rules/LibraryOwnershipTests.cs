using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// What common libraries hand out: an ADO.NET reader or transaction (Execute*, Begin*: factories by name), a logging
/// scope (ILogger.BeginScope), a service scope (CreateScope), and an EF Core DbContext or transaction.
/// </summary>
/// <remarks>
/// The libraries outside the .NET reference assemblies are stood in for by an assembly compiled here, under their real
/// names, and referenced as metadata, as the real packages are. Declared in the test's own source instead, their
/// disposables would be tracked as the project's own, and the manifest's entries wouldn't be tested.
/// </remarks>
public class LibraryOwnershipTests
{
    private const string LibrarySource = """
        using System;

        namespace Microsoft.Extensions.Logging
        {
            public interface ILogger
            {
                IDisposable? BeginScope<TState>(TState state) where TState : notnull;
            }
        }

        namespace Microsoft.Extensions.DependencyInjection
        {
            public interface IServiceScope : IDisposable
            {
                IServiceProvider ServiceProvider { get; }
            }

            public static class ServiceProviderServiceExtensions
            {
                public static IServiceScope CreateScope(this IServiceProvider provider) => null!;
            }
        }

        namespace Microsoft.EntityFrameworkCore
        {
            public class DbContext : IDisposable
            {
                public Infrastructure.DatabaseFacade Database { get; } = new();
                public int SaveChanges() => 0;
                public void Dispose() { }
            }

            public interface IDbContextFactory<TContext> where TContext : DbContext
            {
                TContext CreateDbContext();
            }

            namespace Storage
            {
                public interface IDbContextTransaction : IDisposable
                {
                    void Commit();
                }
            }

            namespace Infrastructure
            {
                public sealed class DatabaseFacade
                {
                    public Storage.IDbContextTransaction BeginTransaction() => null!;
                }
            }
        }
        """;

    private static readonly Lazy<MetadataReference> s_libraries = new(() =>
    {
        var references = TestCompilation.GetReferencesAsync().GetAwaiter().GetResult();
        var compilation = CSharpCompilation.Create(
            "Libraries",
            new[] { CSharpSyntaxTree.ParseText(LibrarySource) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return MetadataReference.CreateFromImage(image.ToArray());
    });

    private static void WithLibraries(Test test) => test.TestState.AdditionalReferences.Add(s_libraries.Value);

    [Fact]
    public Task Ado_Net_Readers_And_Transactions_Are_Owned() => VerifyAnalyzerAsync(Code.Members("""
        void Read(System.Data.Common.DbCommand command)
        {
            using var reader = command.ExecuteReader();
            reader.Read();
        }

        void Leaked(System.Data.Common.DbCommand command)
        {
            var {|PAT001:reader|} = command.ExecuteReader();
            reader.Read();
        }

        async Task ReadAsync(System.Data.Common.DbCommand command)
        {
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
        }

        void Interface(System.Data.IDbCommand command)
        {
            var {|PAT001:reader|} = command.ExecuteReader();
            reader.Read();
        }

        void Transaction(System.Data.Common.DbConnection connection)
        {
            using var transaction = connection.BeginTransaction();
            transaction.Commit();
        }

        void Dropped(System.Data.Common.DbConnection connection) => {|PAT008:connection.BeginTransaction()|};

        int NotAFactory(System.Data.Common.DbCommand command) => command.ExecuteNonQuery();
        """));

    [Fact]
    public Task Logging_And_Service_Scopes_Are_Owned() => VerifyAnalyzerAsync(Code.Members("""
        void Scoped(Microsoft.Extensions.Logging.ILogger logger)
        {
            using (logger.BeginScope("request"))
            {
            }
        }

        void Forgotten(Microsoft.Extensions.Logging.ILogger logger) => {|PAT008:logger.BeginScope("request")|};

        void Services(IServiceProvider provider)
        {
            using var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(provider);
            var {|PAT001:leaked|} = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(provider);
        }
        """), WithLibraries);

    [Fact]
    public Task An_Ef_Core_Context_Is_Owned_When_Created_And_Borrowed_When_Injected() => VerifyAnalyzerAsync(Code.Members("""
        void Created(Microsoft.EntityFrameworkCore.IDbContextFactory<Shop> factory)
        {
            using var db = factory.CreateDbContext();
            using var transaction = db.Database.BeginTransaction();
            transaction.Commit();
        }

        void Leaked(Microsoft.EntityFrameworkCore.IDbContextFactory<Shop> factory)
        {
            var {|PAT001:db|} = factory.CreateDbContext();
            db.SaveChanges();
            var {|PAT001:transaction|} = db.Database.BeginTransaction();
            transaction.Commit();
        }
        """) + """

        public sealed class Shop : Microsoft.EntityFrameworkCore.DbContext { }

        // A context injected by the container: a borrowed parameter, kept for the service's lifetime. Not reported.
        public sealed class Orders
        {
            private readonly Shop _db;

            public Orders(Shop db) => _db = db;

            public int Save() => _db.SaveChanges();
        }
        """, WithLibraries);
}
