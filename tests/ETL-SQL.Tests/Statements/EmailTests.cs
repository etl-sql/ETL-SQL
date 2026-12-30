using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Connectors.Email;
using ETL_SQL.Core;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements
{
    public class EmailTests
    {
        private readonly Evaluator _evaluator;
        private readonly ServiceProvider _serviceProvider;

        public EmailTests()
        {
            _serviceProvider = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            _evaluator = _serviceProvider.GetRequiredService<Evaluator>();

        }

        private sealed class Mailbox(string? defaultFrom) : InMemoryDataSource, IDataSource
        {
            Dictionary<string, string>? IDataSource.Options { get; } = defaultFrom == null ? [] : new() { ["DEFAULT_FROM"] = defaultFrom };
        }

        private async Task<InMemoryDataSource> SendAsync(string sql, string? defaultFrom)
        {
            var mailbox = new Mailbox(defaultFrom);
            _evaluator.Connections["mail"] = mailbox;
            await _evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize()).Parse());
            return mailbox;
        }

        // The page of SMTP promised this, but the parser wanted FROM (#746).
        [Theory]
        [InlineData("", "alerts@example.com")]
        [InlineData("FROM 'me@example.com' ", "me@example.com")]
        public async Task Without_from_the_mail_has_the_default_sender(string from, string expected)
        {
            var mailbox = await SendAsync($"SEND EMAIL TO 'you@example.com' {from}SUBJECT 'Hi' BODY 'Hello' AT 'mail';", "alerts@example.com");
            Assert.Equal(expected, Assert.Single((await mailbox.ReadBatches().FirstAsync()).Rows)["From"]);
        }

        [Fact]
        public async Task Without_any_sender_the_mail_is_not_sent()
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => SendAsync("SEND EMAIL TO 'you@example.com' SUBJECT 'Hi' BODY 'Hello' AT 'mail';", null));
            Assert.Contains("SEND EMAIL needs a FROM clause", error.Message);
        }

        [Fact]
        public async Task TestEmailStatementParsing()
        {
            string script = @"
                CREATE CONNECTION MyEmail AS SMTP('localhost', PORT = 25);

                 SEND EMAIL FROM 'sender@example.com'
                    TO 'test@example.com'
                    SUBJECT 'Test Alert'
                    BODY 'This is a test message'
                    AT MyEmail;
            ";

            // If we can parse it, it means the grammar is correct
            var tokens = new Lexer(script).Tokenize();
            var parser = new Parser(tokens);
            var program = parser.Parse();

            Assert.Equal(2, program.Statements.Count);
            Assert.IsType<CreateConnectionStatement>(program.Statements[0]);
            Assert.IsType<EmailStatement>(program.Statements[1]);

            var emailStmt = (EmailStatement)program.Statements[1];
            Assert.Equal("'test@example.com'", emailStmt.To.ToSql());
            Assert.Equal("'Test Alert'", emailStmt.Subject.ToSql());
            Assert.Equal("'This is a test message'", emailStmt.Body.ToSql());
            Assert.NotNull(emailStmt.ConnectionName);
            Assert.Equal("MyEmail", emailStmt.ConnectionName!.ToSql());
        }

        [Fact]
        public async Task TestEmailStatementWithCcAndAttachments()
        {
            string script = @"
                 SEND EMAIL FROM 'a@b.com' TO 'a@b.com'
                    SUBJECT 'S'
                    BODY 'B'
                    CC ['c@d.com', 'e@f.com']
                    BCC 'g@h.com'
                    ATTACH ['file1.txt', 'file2.txt'];
            ";

            var tokens = new Lexer(script).Tokenize();
            var parser = new Parser(tokens);
            var program = parser.Parse();

            var emailStmt = (EmailStatement)program.Statements[0];
            Assert.NotNull(emailStmt.Cc);
            Assert.Equal(2, emailStmt.Cc!.Count);
            Assert.NotNull(emailStmt.Bcc);
            Assert.Single(emailStmt.Bcc!);
            Assert.NotNull(emailStmt.Attachments);
            Assert.Equal(2, emailStmt.Attachments!.Count);
        }

        [Fact]
        public async Task TestEmailExecution()
        {
            // We'll mock a data source and check if WriteBatches is called
            var mockSmtp = new MockSmtpDataSource();
            _evaluator.Connections["TestSMTP"] = mockSmtp;

            string script = "SEND EMAIL FROM 'f@f.com' TO 't@t.com' SUBJECT 'S' BODY 'B' AT TestSMTP;";
            var tokens = new Lexer(script).Tokenize();
            var parser = new Parser(tokens);
            var program = parser.Parse();

            await _evaluator.Evaluate(program);

            Assert.True(mockSmtp.Sent);
            Assert.Equal("t@t.com", mockSmtp.LastTo);
        }
    }

    public class MockSmtpDataSource : IDataSource
    {
        public bool Sent { get; private set; }
        public string? LastTo { get; private set; }
        public string Path => "mock";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "SMTP";

        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) { yield break; }

        public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false)
        {
            await foreach (var b in batches)
            {
                foreach (var r in b.Rows)
                {
                    Sent = true;
                    LastTo = r["To"]?.ToString();
                }
            }
        }

        public Task TruncateAsync() => Task.CompletedTask;
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult(Enumerable.Empty<string>());
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
