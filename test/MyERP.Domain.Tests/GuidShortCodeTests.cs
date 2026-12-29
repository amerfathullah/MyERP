using System;
using System.Linq;
using Microsoft.Extensions.Options;
using Shouldly;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP;

/// <summary>
/// Generated document numbers used to take the first characters of a sequential id. Those are a
/// timestamp, so documents created within hours of each other got the same number.
/// </summary>
public class GuidShortCodeTests
{
    [Theory]
    [InlineData(SequentialGuidType.SequentialAsString)]
    [InlineData(SequentialGuidType.SequentialAsBinary)]
    [InlineData(SequentialGuidType.SequentialAtEnd)]
    public void ToShortCode_IsDistinctForIdsCreatedTogether(SequentialGuidType type)
    {
        var generator = new SequentialGuidGenerator(Options.Create(
            new AbpSequentialGuidGeneratorOptions { DefaultSequentialGuidType = type }));

        var codes = Enumerable.Range(0, 200).Select(_ => generator.Create().ToShortCode()).ToList();

        codes.Distinct().Count().ShouldBe(codes.Count);
        codes.ShouldAllBe(c => c.Length == 8);
    }

    [Fact]
    public void ToShortCode_MatchesTheAngularFunction()
    {
        // Same id and result as shared/utils/short-id.util.spec.ts.
        Guid.Parse("3a25ceb7-93b4-875f-35e2-22a7440c0d71").ToShortCode().ShouldBe("875F35E2");
    }
}
