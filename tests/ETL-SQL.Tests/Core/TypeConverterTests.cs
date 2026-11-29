using System;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using Xunit;

namespace ETL_SQL.Tests.Core
{
    public class TypeConverterTests
    {
        [Theory]
        [InlineData("123", "INT", 123)]
        [InlineData("123.45", "DECIMAL", 123.45)]
        [InlineData("true", "BIT", true)]
        [InlineData("2023-01-01", "DATE", "2023-01-01")]
        [InlineData("2023-01-01", "DATETIME", "2023-01-01")]
        [InlineData("612495f8-8e32-4c4d-993e-17e18a244e6b", "GUID", "612495f8-8e32-4c4d-993e-17e18a244e6b")]
        public void TestSuccessfulCasts(object value, string typeName, object expected)
        {
            var result = TypeConverter.Cast(value, typeName);

            if (typeName == "DATE")
            {
                Assert.Equal(DateOnly.Parse(expected.ToString()!, System.Globalization.CultureInfo.InvariantCulture), (DateOnly)result!);
            }
            else if (typeName == "DATETIME")
            {
                Assert.Equal(DateTime.Parse(expected.ToString()!, System.Globalization.CultureInfo.InvariantCulture), (DateTime)result!);
            }
            else if (typeName == "GUID")
            {
                Assert.Equal(Guid.Parse(expected.ToString()!), (Guid)result!);
            }
            else if (typeName == "DECIMAL" || typeName == "INT")
            {
                // INT and DECIMAL both store as decimal at runtime — the engine uses decimal as its
                // universal numeric type. INT vs DECIMAL matters for schema validation, not CLR type.
                Assert.Equal(Convert.ToDecimal(expected), Convert.ToDecimal(result));
            }
            else
            {
                Assert.Equal(expected, result);
            }
        }

        [Theory]
        [InlineData("not-a-number", "INT")]
        [InlineData("not-a-date", "DATE")]
        [InlineData("not-a-guid", "GUID")]
        [InlineData("not-a-bool", "BIT")]
        public void TestFailingCasts(object value, string typeName)
        {
            var ex = Assert.Throws<ExecutionException>(() => TypeConverter.Cast(value, typeName));
            Assert.Contains($"Failed to cast value '{value}' to type '{typeName}'", ex.Message);
        }

        [Fact]
        public void TestUnknownTypeReturnsOriginalValue()
        {
            var value = "some-value";
            var result = TypeConverter.Cast(value, "UNKNOWN_TYPE");
            Assert.Equal(value, result);
        }

        [Fact]
        public void TestVarbinaryCast()
        {
            var base64 = "SGVsbG8="; // "Hello"
            var result = TypeConverter.Cast(base64, "VARBINARY");
            Assert.IsType<byte[]>(result);
            Assert.Equal("Hello", System.Text.Encoding.UTF8.GetString((byte[])result));
        }

        [Fact]
        public void TestDateTimeOffsetAndPrecisionCasts()
        {
            var offsetStr = "2026-07-02 10:05:51.1234567 -05:00";
            var resultOffset = TypeConverter.Cast(offsetStr, "DATETIMEOFFSET");
            Assert.IsType<DateTimeOffset>(resultOffset);
            var dto = (DateTimeOffset)resultOffset;
            Assert.Equal(2026, dto.Year);
            Assert.Equal(7, dto.Month);
            Assert.Equal(2, dto.Day);
            Assert.Equal(10, dto.Hour);
            Assert.Equal(5, dto.Minute);
            Assert.Equal(51, dto.Second);
            Assert.Equal(1234567, dto.Ticks % 10000000);
            Assert.Equal(TimeSpan.FromHours(-5), dto.Offset);

            var resultDt3 = TypeConverter.Cast(offsetStr, "DATETIME(3)");
            Assert.IsType<DateTime>(resultDt3);
            var dt3 = (DateTime)resultDt3;
            Assert.Equal(123, dt3.Millisecond);
            Assert.Equal(0, (dt3.Ticks % 10000000) % 10000);

            var resultDto5 = TypeConverter.Cast(offsetStr, "DATETIMEOFFSET(5)");
            Assert.IsType<DateTimeOffset>(resultDto5);
            var dto5 = (DateTimeOffset)resultDto5;
            Assert.Equal(1234500, dto5.Ticks % 10000000);
            Assert.Equal(TimeSpan.FromHours(-5), dto5.Offset);
        }

        [Fact]
        public void DateTimeOffsetCastPreservesOffsetIndependentOfMachineZone()
        {
            var result = Assert.IsType<DateTimeOffset>(
                TypeConverter.Cast("2026-01-02T03:04:05.1234567+09:30", "DATETIMEOFFSET"));

            Assert.Equal(TimeSpan.FromHours(9.5), result.Offset);
            Assert.Equal(3, result.Hour);
            Assert.Equal(1234567, result.Ticks % TimeSpan.TicksPerSecond);
            Assert.Throws<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() =>
                TypeConverter.Cast("2026-01-02T03:04:05Z", "DATETIMEOFFSET(8)"));
        }

        // CAST to a string type gave the server's locale text ('1/8/2024 12:00:00 AM' on Windows
        // en-US, '01/08/2024 00:00:00' on Linux), so the same query differed between hosts.
        // A German culture also turns 1.5 into '1,5'. The text must not depend on the culture.
        [Theory]
        [InlineData("en-US")]
        [InlineData("de-DE")]
        [InlineData("")]
        public void StringCastTextDoesNotDependOnCulture(string cultureName)
        {
            var previous = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(cultureName);
                Assert.Equal("2024-01-08", TypeConverter.Cast(new DateOnly(2024, 1, 8), "STRING"));
                Assert.Equal("2024-01-08 00:00:00", TypeConverter.Cast(new DateTime(2024, 1, 8), "STRING"));
                Assert.Equal("2024-01-08 09:30:05.25", TypeConverter.Cast(new DateTime(2024, 1, 8, 9, 30, 5, 250), "VARCHAR(30)"));
                Assert.Equal("2024-01-08 09:30:05.0000001", TypeConverter.Cast(new DateTime(2024, 1, 8, 9, 30, 5).AddTicks(1), "NVARCHAR"));
                Assert.Equal("2024-01-08 09:30:05 +05:30",
                    TypeConverter.Cast(new DateTimeOffset(2024, 1, 8, 9, 30, 5, TimeSpan.FromHours(5.5)), "STRING"));
                Assert.Equal("1.5", TypeConverter.Cast(1.5d, "STRING"));
                Assert.Equal("1234.50", TypeConverter.Cast(1234.50m, "TEXT"));
                Assert.Equal("01:02:03", TypeConverter.Cast(new TimeSpan(1, 2, 3), "CHAR"));
                Assert.Equal("already text", TypeConverter.Cast("already text", "VARCHAR2"));
                Assert.Equal("True", TypeConverter.Cast(true, "STRING"));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previous;
            }
        }

        // A LIST arrives as text from a report control, a Ctrl+click selection, or --var, and
        // IN @list only matches element by element when the value is a real list.
        [Theory]
        [InlineData("North,South", new[] { "North", "South" })]
        [InlineData(" North , South ", new[] { "North", "South" })]
        [InlineData("North", new[] { "North" })]
        [InlineData("[\"North\",\"South, East\"]", new[] { "North", "South, East" })]
        [InlineData("[]", new string[0])]
        [InlineData("", new string[0])]
        public void ListCastSplitsTextIntoItems(string value, string[] expected)
        {
            var result = Assert.IsType<List<object?>>(TypeConverter.Cast(value, "LIST"));
            Assert.Equal(expected, result.Select(item => item?.ToString()).ToArray());
        }

        [Fact]
        public void ListCastKeepsJsonNumbersNumericAndListsAsTheyAre()
        {
            var numbers = Assert.IsType<List<object?>>(TypeConverter.Cast("[1, 2.5]", "LIST"));
            Assert.Equal(new object?[] { 1m, 2.5m }, numbers);

            var list = new List<object?> { "North" };
            Assert.Same(list, TypeConverter.Cast(list, "LIST"));
            Assert.Equal(new object?[] { 7m }, Assert.IsType<List<object?>>(TypeConverter.Cast(7m, "LIST")));
        }
    }
}
