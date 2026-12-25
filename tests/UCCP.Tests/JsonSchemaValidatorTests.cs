using System.Diagnostics;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Runtime.Validation;

namespace UCCP.Tests
{
    public class JsonSchemaValidatorTests
    {
        private readonly JsonSchemaValidator _validator = new JsonSchemaValidator();

        private static readonly JObject RecordSchema = JObject.Parse(@"{
            ""type"": ""object"",
            ""required"": [""name"", ""count""],
            ""additionalProperties"": false,
            ""properties"": {
                ""name"": { ""type"": ""string"", ""minLength"": 2, ""maxLength"": 5, ""pattern"": ""^[a-z]+$"" },
                ""count"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 10 },
                ""ratio"": { ""type"": ""number"", ""exclusiveMinimum"": 0, ""multipleOf"": 0.5 },
                ""mode"": { ""enum"": [""fast"", ""safe""] },
                ""version"": { ""const"": 2 },
                ""tags"": { ""type"": ""array"", ""minItems"": 1, ""maxItems"": 3, ""uniqueItems"": true, ""items"": { ""type"": ""string"" } }
            }
        }");

        private static JObject ValidRecord()
        {
            return new JObject { ["name"] = "abc", ["count"] = 3 };
        }

        private JsonSchemaValidationError SingleError(JObject instance)
        {
            var result = _validator.Validate(instance, RecordSchema);
            Assert.False(result.IsValid);
            return Assert.Single(result.Errors);
        }

        [Fact]
        public void ValidInstance_Passes()
        {
            var instance = ValidRecord();
            instance["ratio"] = 1.5;
            instance["mode"] = "safe";
            instance["version"] = 2.0;
            instance["tags"] = new JArray("x", "y");

            Assert.True(_validator.Validate(instance, RecordSchema).IsValid);
        }

        [Fact]
        public void Required_ReportsMissingPropertyPath()
        {
            var error = SingleError(new JObject { ["name"] = "abc" });

            Assert.Equal("required", error.Keyword);
            Assert.Equal("$.count", error.Path);
        }

        [Fact]
        public void Type_RejectsMismatch_ButAcceptsIntegralFloatForInteger()
        {
            var mismatch = ValidRecord();
            mismatch["count"] = "three";
            var integral = ValidRecord();
            integral["count"] = 4.0;

            Assert.Equal("type", SingleError(mismatch).Keyword);
            Assert.True(_validator.Validate(integral, RecordSchema).IsValid);
        }

        [Fact]
        public void EnumAndConst_RejectUnknownValues()
        {
            var badEnum = ValidRecord();
            badEnum["mode"] = "turbo";
            var badConst = ValidRecord();
            badConst["version"] = 3;

            Assert.Equal("enum", SingleError(badEnum).Keyword);
            Assert.Equal("const", SingleError(badConst).Keyword);
        }

        [Fact]
        public void MinimumMaximumAndExclusiveBounds_AreEnforced()
        {
            var tooSmall = ValidRecord();
            tooSmall["count"] = 0;
            var tooLarge = ValidRecord();
            tooLarge["count"] = 11;
            var zeroRatio = ValidRecord();
            zeroRatio["ratio"] = 0;
            var notMultiple = ValidRecord();
            notMultiple["ratio"] = 0.7;

            Assert.Equal("minimum", SingleError(tooSmall).Keyword);
            Assert.Equal("maximum", SingleError(tooLarge).Keyword);
            Assert.Equal("exclusiveMinimum", SingleError(zeroRatio).Keyword);
            Assert.Equal("multipleOf", SingleError(notMultiple).Keyword);
        }

        [Fact]
        public void StringLengthAndPattern_AreEnforced()
        {
            var tooShort = ValidRecord();
            tooShort["name"] = "a";
            var tooLong = ValidRecord();
            tooLong["name"] = "abcdef";
            var badPattern = ValidRecord();
            badPattern["name"] = "AB1";

            Assert.Equal("minLength", SingleError(tooShort).Keyword);
            Assert.Equal("maxLength", SingleError(tooLong).Keyword);
            Assert.Equal("pattern", SingleError(badPattern).Keyword);
        }

        [Fact]
        public void ArrayKeywords_AndItemPaths_AreReported()
        {
            var empty = ValidRecord();
            empty["tags"] = new JArray();
            var tooMany = ValidRecord();
            tooMany["tags"] = new JArray("a", "b", "c", "d");
            var duplicate = ValidRecord();
            duplicate["tags"] = new JArray("a", "a");
            var wrongItem = ValidRecord();
            wrongItem["tags"] = new JArray("a", 5);

            Assert.Equal("minItems", SingleError(empty).Keyword);
            Assert.Equal("maxItems", SingleError(tooMany).Keyword);
            Assert.Equal("uniqueItems", SingleError(duplicate).Keyword);

            var itemError = SingleError(wrongItem);
            Assert.Equal("type", itemError.Keyword);
            Assert.Equal("$.tags[1]", itemError.Path);
        }

        [Fact]
        public void AdditionalProperties_RejectsUnknown_ButAllowsReservedApprovalToken()
        {
            var unknown = ValidRecord();
            unknown["extra"] = true;
            var withToken = ValidRecord();
            withToken["approvalToken"] = "appr_ticket:abc";

            Assert.Equal("additionalProperties", SingleError(unknown).Keyword);
            Assert.True(_validator.Validate(withToken, RecordSchema).IsValid);
        }

        [Fact]
        public void Pattern_CatastrophicBacktracking_TimesOutWithStructuredError()
        {
            var validator = new JsonSchemaValidator(new JsonSchemaValidatorOptions { RegexTimeout = TimeSpan.FromMilliseconds(100) });
            var schema = JObject.Parse(@"{ ""type"": ""string"", ""pattern"": ""^(a+)+$"" }");
            var hostile = new string('a', 5000) + "!";

            var sw = Stopwatch.StartNew();
            var result = validator.Validate(new JValue(hostile), schema);
            sw.Stop();

            var error = Assert.Single(result.Errors);
            Assert.Equal("pattern", error.Keyword);
            Assert.Equal("$", error.Path);
            Assert.Contains("timeout", error.Message);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Validation took {sw.Elapsed}.");
        }

        [Fact]
        public void Pattern_InvalidRegex_ReturnsValidationErrorInsteadOfThrowing()
        {
            var schema = JObject.Parse(@"{ ""type"": ""string"", ""pattern"": ""(unclosed"" }");

            var error = Assert.Single(_validator.Validate(new JValue("x"), schema).Errors);

            Assert.Equal("pattern", error.Keyword);
            Assert.Contains("not a valid regular expression", error.Message);
        }

        [Fact]
        public async Task Runtime_ReturnsStructuredValidationDetails()
        {
            var fixture = new RuntimeFixture();
            var executor = fixture.Register("records.item.create@v1", configure: d => d.InputSchema = RecordSchema);

            var response = await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope
                {
                    CapabilityId = "records.item.create@v1",
                    Payload = new JObject { ["name"] = "abc", ["count"] = 99, ["idempotencyKey"] = "not-validated" }
                },
                TestPrincipals.Create("user_1"));

            Assert.Equal(ExecutionStatus.Failed, response.Status);
            Assert.Equal("UCCP_400_VALIDATION_ERROR", response.Error.Code);
            var errors = (JArray)response.Error.Details["errors"]!;
            var error = Assert.Single(errors);
            Assert.Equal("maximum", (string?)error["keyword"]);
            Assert.Equal("$.count", (string?)error["path"]);
            Assert.Equal(0, executor.Calls);
        }
    }
}
