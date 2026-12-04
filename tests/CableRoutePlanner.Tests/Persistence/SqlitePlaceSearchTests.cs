using CableRoutePlanner.Application;
using CableRoutePlanner.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class SqlitePlaceSearchTests
{
    private static readonly string[] DuplicateContexts = ["Лагойск", "Мінск"];
    private static readonly string[] OrderedCorpusNumbers = ["12к2", "12к20"];

    [Fact]
    public async Task LegacyMapReportsMissingIndex()
    {
        using SearchMap map = new(indexed: false);
        PlaceSearchResponse result = await map.Search.SearchAsync("Минск", CancellationToken.None);
        Assert.Equal(PlaceSearchAvailability.MissingIndex, result.Availability);
        Assert.Empty(result.Results);
    }

    [Fact]
    public async Task NewerIndexAndMissingRequiredBTreeReportUnsupported()
    {
        using SearchMap newer = new();
        using SearchMap unindexed = new();
        newer.Execute("UPDATE search_metadata SET value = '2';");
        unindexed.Execute("DROP INDEX search_tokens_by_place;");
        Assert.Equal(PlaceSearchAvailability.UnsupportedIndex,
            (await newer.Search.SearchAsync("Минск", CancellationToken.None)).Availability);
        Assert.Equal(PlaceSearchAvailability.UnsupportedIndex,
            (await unindexed.Search.SearchAsync("Минск", CancellationToken.None)).Availability);
    }

    [Fact]
    public async Task PartialIndexAndCorruptDatabaseReportUnsupportedEvenForBlankQuery()
    {
        using SearchMap partial = new();
        using SearchMap corrupt = new();
        partial.Execute("DROP TABLE search_places;");
        File.WriteAllText(corrupt.DatabasePath, "Invalid SQLite package");
        Assert.Equal(PlaceSearchAvailability.UnsupportedIndex,
            (await partial.Search.SearchAsync("", CancellationToken.None)).Availability);
        Assert.Equal(PlaceSearchAvailability.UnsupportedIndex,
            (await corrupt.Search.SearchAsync("", CancellationToken.None)).Availability);
    }

    [Fact]
    public async Task UnusableGeometryIsSkippedWithoutHidingValidMappedPlace()
    {
        using SearchMap map = new();
        map.Add(1, "Settlement", "Дзёрнава", "", "", "дзернава");
        map.Add(2, "Settlement", "Дзёрнава", "", "", "дзернава");
        map.Add(3, "Settlement", "Дзёрнава", "", "", "дзернава");
        map.Execute("UPDATE search_places SET wkb = 'bad geometry' WHERE id=1;");
        map.Execute("UPDATE search_places SET minx = 28, maxx = 29 WHERE id=2;");
        PlaceSearchResult result = Assert.Single((await map.Search.SearchAsync("Дзёрнава",
            CancellationToken.None)).Results);
        Assert.Equal("3", result.SourceId);
        Assert.True(result.Bounds.Contains(result.Coordinate));
        Assert.Equal(21, result.Wkb.Length);
    }

    [Fact]
    public async Task SettlementVariantsAndDuplicateStreetContextsRemainSeparate()
    {
        using SearchMap map = new();
        map.Add(1, "Settlement", "Мінск", "", "", "мінск", "минск");
        map.Add(2, "Street", "Садовая", "Мінск", "", "мінск", "минск", "садовая");
        map.Add(3, "Street", "Садовая", "Лагойск", "", "лагойск", "садовая");

        PlaceSearchResponse settlement = await map.Search.SearchAsync("МИНСК", CancellationToken.None);
        Assert.Equal(PlaceKind.Settlement, settlement.Results[0].Kind);
        PlaceSearchResponse duplicates = await map.Search.SearchAsync("Садовая ул.", CancellationToken.None);
        Assert.Equal(DuplicateContexts, duplicates.Results.Select(x => x.Context));
        PlaceSearchResponse street = await map.Search.SearchAsync("вул. сад мінск", CancellationToken.None);
        Assert.Equal("Мінск", Assert.Single(street.Results).Context);
    }

    [Fact]
    public async Task ExactHouseCorpusWinsOverSuffixSuggestionAndUnmappedNumberIsEmpty()
    {
        using SearchMap map = new();
        map.Add(1, "House", "Садовая", "Мінск", "12к20", "садовая", "мінск", "12к20");
        map.Add(2, "House", "Садовая", "Мінск", "12к2", "садовая", "мінск", "12к2");
        map.Add(3, "House", "Садовая", "Мінск", "12/1", "садовая", "мінск", "12/1");
        map.Add(4, "Street", "Садовая", "Мінск", "", "садовая", "мінск");
        map.Add(5, "House", "Садовая", "Мінск", "12ак3", "садовая", "мінск", "12ак3");

        PlaceSearchResponse house = await map.Search.SearchAsync("№ 12 корп. 2 мінск садовая", CancellationToken.None);
        Assert.Equal(OrderedCorpusNumbers, house.Results.Select(x => x.HouseNumber));
        Assert.Equal("12/1", Assert.Single((await map.Search.SearchAsync("Садовая 12/1",
            CancellationToken.None)).Results).HouseNumber);
        Assert.Equal("12ак3", Assert.Single((await map.Search.SearchAsync("Садовая 12а к. 3",
            CancellationToken.None)).Results).HouseNumber);
        Assert.Empty((await map.Search.SearchAsync("Садовая 99а", CancellationToken.None)).Results);
    }

    [Fact]
    public async Task StreetWithoutNumberDoesNotLoseMappedStreetToManyHouseRows()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                seed.Add(index, "House", "Садовая", "Лагойск", "3", "садовая", "лагойск", "3");
            }
        });

        map.Add(200, "Street", "Садовая", "Лагойск", "", "садовая", "лагойск");
        Assert.Equal(PlaceKind.Street, Assert.Single((await map.Search.SearchAsync("Садовая",
            CancellationToken.None)).Results).Kind);
    }

    [Theory]
    [InlineData("Settlement", "Дубки", "дубкі")]
    [InlineData("Street", "Лесная", "лясная")]
    public async Task ExactNameAliasBeatsMoreThanOneHundredContextOnlyMatches(
        string kind, string name, string alias)
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                seed.Add(index, "Street", "Другая улица", alias, "", "другая", alias);
            }
        });

        map.Add(999, kind, name, "", "", alias, "\u001f" + alias);
        PlaceSearchResponse response = await map.Search.SearchAsync(alias, CancellationToken.None);
        Assert.Equal("999", response.Results[0].SourceId);
        Assert.Equal(name, response.Results[0].Name);
        Assert.Equal(PlaceSearchLimits.ResultCount, response.Results.Count);
    }

    [Fact]
    public async Task ExactHouseNumberPrecedesMoreThanOneHundredNumericStreetTokenMatches()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                string number = (1000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture);
                seed.Add(index, "House", "8 Марта", "Минск", number, "8", "марта", "минск", number, "\u001e" + number);
            }
        });

        for (int index = 200; index < 205; index++)
        {
            map.Add(index, "House", "8 Марта", "Ивье", "8", "8", "марта", "ивье", "\u001e8");
        }

        map.Add(999, "House", "8 Марта", "Минск", "8", "8", "марта", "минск", "\u001e8");
        PlaceSearchResponse result = await map.Search.SearchAsync("Минск 8 Марта 8", CancellationToken.None);
        Assert.Equal(PlaceSearchLimits.ResultCount, result.Results.Count);
        Assert.Equal("999", result.Results[0].SourceId);
        Assert.Equal("8", result.Results[0].HouseNumber);
        Assert.All(result.Results, place => Assert.Equal("Минск", place.Context));
    }

    [Theory]
    [InlineData("Минск 8 Марта", false)]
    [InlineData("УЛ. МАРТА МИНСК 8", false)]
    [InlineData("8 Марта Минск 8", true)]
    [InlineData("№ 8 МИНСК ул. 8 МАРТА", true)]
    public async Task LocalityAndNumericStreetReserveItsSuggestionWhileAnExtraNumberPrioritizesTheHouse(
        string query, bool requestsHouse)
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                string number = (1000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture);
                seed.Add(index, "House", "8 Марта", "Минск", number, "8", "марта", "минск", number, "\u001e" + number);
            }
        });
        map.Add(998, "House", "8 Марта", "Минск", "8", "8", "марта", "минск", "\u001e8");
        map.Add(999, "Street", "8 Марта", "Минск", "", "8", "марта", "минск", "\u001f8 марта");
        map.Add(1000, "Street", "8 Марта", "Ивье", "", "8", "марта", "ивье", "\u001f8 марта");

        PlaceSearchResponse response = await map.Search.SearchAsync(query, CancellationToken.None);

        Assert.Equal(PlaceSearchLimits.ResultCount, response.Results.Count);
        Assert.Equal(requestsHouse ? "998" : "999", response.Results[0].SourceId);
        Assert.All(response.Results, result => Assert.Equal("Минск", result.Context));
        if (!requestsHouse)
        {
            Assert.Equal(PlaceKind.Street, response.Results[0].Kind);
        }
    }

    [Theory]
    [InlineData("МІНСК вул. 8 САКАВІКА")]
    [InlineData("8 сакавіка мінск")]
    public async Task NumericStreetUsesCompleteMappedAliasesForNameAndLocality(string query)
    {
        using SearchMap map = new();
        map.Add(1, "House", "8 Марта", "Минск", "8", "8", "марта", "сакавіка", "минск", "мінск", "\u001e8");
        map.Add(999, "Street", "8 Марта", "Минск", "", "8", "марта", "сакавіка", "минск", "мінск",
            "\u001f8 марта", "\u001f8 сакавіка");
        map.Execute("UPDATE search_places SET names='[\"8 Марта\",\"8 Сакавіка\",\"Минск\",\"Мінск\"]' WHERE id=999;");

        map.Add(998, "Settlement", "Минск", "", "", "минск", "мінск", "\u001fминск", "\u001fмінск");
        map.Execute("UPDATE search_places SET names='[\"Минск\",\"Мінск\"]' WHERE id=998;");

        PlaceSearchResponse response = await map.Search.SearchAsync(query, CancellationToken.None);

        Assert.Equal("999", response.Results[0].SourceId);
        Assert.Equal(PlaceKind.Street, response.Results[0].Kind);
    }

    [Fact]
    public async Task UnprovenLocalityAliasRemainsApproximateInsteadOfGainingStreetPriority()
    {
        using SearchMap map = new();
        map.Add(1, "House", "8 Марта", "Городок", "8", "8", "марта", "городок", "гарадок", "\u001e8");
        map.Add(999, "Street", "8 Марта", "Городок", "", "8", "марта", "городок", "гарадок", "\u001f8 марта");
        map.Execute("UPDATE search_places SET names='[\"8 Марта\",\"Городок\",\"Гарадок\"]' WHERE id=999;");
        // V1's flat names cannot prove that Гарадок is a locality alias.
        // Ordinary token fallback stays usable, without protected exact status.
        PlaceSearchResponse response = await map.Search.SearchAsync("Гарадок 8 Марта", CancellationToken.None);
        Assert.Equal("1", response.Results[0].SourceId);
        Assert.Contains(response.Results, result => result.SourceId == "999");
    }

    [Theory]
    [InlineData("Минск Садовая", "Садовая", "Минск", "садовая", "минск")]
    [InlineData("Старые Дороги 8 Марта", "8 Марта", "Старые Дороги", "8", "марта")]
    public async Task LocalityAndStreetPreserveNonnumericAndMultiwordContext(
        string query, string street, string locality, string first, string second)
    {
        using SearchMap map = new();
        map.Add(1, "House", street, locality, "8", first, second, "старые", "дороги", "\u001e8");
        map.Add(999, "Street", street, locality, "", first, second, "старые", "дороги",
            street == "8 Марта" ? "\u001f8 марта" : "\u001fсадовая");
        PlaceSearchResponse response = await map.Search.SearchAsync(query, CancellationToken.None);
        Assert.Equal("999", response.Results[0].SourceId);
    }

    [Fact]
    public async Task LiteralLongerNumericStreetAndExplicitHouseRemainSeparateInterpretations()
    {
        using SearchMap map = new();
        map.Add(1, "House", "8 Марта", "Минск", "8", "8", "марта", "минск", "\u001e8");
        map.Add(2, "Street", "8 Марта", "Минск", "", "8", "марта", "минск", "\u001f8 марта");
        map.Add(3, "Street", "8 Марта 8", "Минск", "", "8", "марта", "минск", "\u001f8 марта");
        PlaceSearchResponse response = await map.Search.SearchAsync("Минск 8 Марта 8", CancellationToken.None);
        Assert.Equal("1", response.Results[0].SourceId);
        Assert.Equal("3", response.Results[1].SourceId);
        Assert.Contains(response.Results, result => result.SourceId == "2");
    }

    [Fact]
    public async Task ExactNumericStreetOwnNamePrecedesEarlierLongerNamesBeforeTheCandidateCap()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                string suffix = (1000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture);
                seed.Add(index, "Street", "8 Марта Северная " + suffix, "Минск", "", "8", "марта", "минск", "северная", suffix,
                    "\u001f" + suffix + " 8 марта северная");
            }
        });
        map.Add(998, "House", "8 Марта", "Минск", "8", "8", "марта", "минск", "\u001e8");
        map.Add(999, "Street", "8 Марта", "Минск", "", "8", "марта", "минск", "\u001f8 марта");
        PlaceSearchResponse result = await map.Search.SearchAsync("Минск 8 Марта", CancellationToken.None);
        Assert.Equal("999", result.Results[0].SourceId);
        Assert.Equal(PlaceSearchLimits.ResultCount, result.Results.Count);
    }

    [Theory]
    [InlineData("Минск 8 Марта", "999")]
    [InlineData("Минск 8 Марта 8", "1")]
    public async Task HousePriorityConsumesTheActuallyMatchedStreetAlias(string query, string firstId)
    {
        using SearchMap map = new();
        map.Add(1, "House", "Восьмого Марта", "Минск", "8", "восьмого", "8", "марта", "минск", "\u001e8");
        map.Add(999, "Street", "Восьмого Марта", "Минск", "", "восьмого", "8", "марта", "минск",
            "\u001fвосьмого марта", "\u001f8 марта");
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\",\"Минск\"]';");
        PlaceSearchResponse result = await map.Search.SearchAsync(query, CancellationToken.None);
        Assert.Equal(firstId, result.Results[0].SourceId);
    }

    [Fact]
    public async Task HousePriorityDoesNotCombineFragmentsOfDifferentStreetAliases()
    {
        using SearchMap map = new();
        map.Add(1, "House", "Марта", "Минск", "8", "марта", "северная", "8", "минск", "\u001e8");
        map.Execute("UPDATE search_places SET names='[\"Марта\",\"Северная улица\",\"Минск\"]';");
        map.Add(2, "Street", "Марта", "Минск", "", "марта", "северная", "минск", "\u001fмарта", "\u001fсеверная");
        map.Add(999, "Street", "8 Марта Северная", "Минск", "", "8", "марта", "северная", "минск", "\u001f8 марта северная");
        Assert.Equal("999", (await map.Search.SearchAsync("Минск 8 Марта Северная", CancellationToken.None)).Results[0].SourceId);
        Assert.Equal("1", (await map.Search.SearchAsync("Минск Марта 8", CancellationToken.None)).Results[0].SourceId);
    }

    [Fact]
    public async Task MissingAliasColumnReportsUnsupportedForBlankAndPopulatedQueries()
    {
        using SearchMap map = new();
        map.Execute("ALTER TABLE search_places DROP COLUMN names;");
        Assert.Equal(PlaceSearchAvailability.UnsupportedIndex,
            (await map.Search.SearchAsync("", CancellationToken.None)).Availability);
        Assert.Equal(PlaceSearchAvailability.UnsupportedIndex,
            (await map.Search.SearchAsync("Минск 8 Марта", CancellationToken.None)).Availability);
    }

    [Fact]
    public async Task ExactStreetDoesNotCombineFragmentsOfDifferentOwnAliases()
    {
        using SearchMap map = new();
        map.Add(1, "Street", "8 Марта", "Минск", "", "8", "марта", "минск", "лесная",
            "\u001f8 марта", "\u001fлесная");
        map.Execute("UPDATE search_places SET names='[\"8 Марта\",\"Лесная\",\"Минск\"]' WHERE id=1;");
        map.Add(999, "Street", "8 Марта Лесная", "Минск", "", "8", "марта", "лесная", "минск",
            "\u001f8 лесная марта");
        PlaceSearchResponse response = await map.Search.SearchAsync("Минск 8 Марта Лесная", CancellationToken.None);
        Assert.Equal("999", response.Results[0].SourceId);
    }

    [Fact]
    public async Task NumericLocalityTokenIsNotAlsoTreatedAsARequestedHouse()
    {
        using SearchMap map = new();
        map.Add(1, "House", "Садовая", "Город 8", "8", "садовая", "город", "8", "\u001e8");
        map.Add(999, "Street", "Садовая", "Город 8", "", "садовая", "город", "8", "\u001fсадовая");
        Assert.Equal("999", (await map.Search.SearchAsync("Город 8 Садовая", CancellationToken.None)).Results[0].SourceId);
        Assert.Equal("1", (await map.Search.SearchAsync("Город 8 Садовая 8", CancellationToken.None)).Results[0].SourceId);
    }

    [Fact]
    public async Task MalformedMappedAliasesReportAnUnsupportedIndex()
    {
        using SearchMap map = new();
        map.Add(1, "Street", "8 Марта", "Минск", "", "8", "сакавіка", "мінск", "\u001f8 сакавіка");
        map.Execute("UPDATE search_places SET names='invalid JSON';");
        PlaceSearchResponse response = await map.Search.SearchAsync("Мінск 8 Сакавіка", CancellationToken.None);
        Assert.Equal(PlaceSearchAvailability.UnsupportedIndex, response.Availability);
        Assert.Empty(response.Results);
    }

    [Fact]
    public async Task MaximumTokenQueryBatchesOwnNamesWithinTheExistingRequestLimit()
    {
        using SearchMap map = new();
        string[] words = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "минск"];
        map.Add(1, "House", "1 2 3 4 5 6 7 8 9 10 11", "Минск", "8", [.. words, "\u001e8"]);
        map.Add(999, "Street", "1 2 3 4 5 6 7 8 9 10 11", "Минск", "", [.. words, "\u001f1 10 11 2 3 4 5 6 7 8 9"]);
        PlaceSearchResponse response = await map.Search.SearchAsync("Минск 1 2 3 4 5 6 7 8 9 10 11", CancellationToken.None);
        Assert.Equal(PlaceSearchAvailability.Available, response.Availability);
        Assert.Equal("999", response.Results[0].SourceId);
        Assert.Equal(2, response.Results.Count);
    }

    [Fact]
    public async Task BareNumberKeepsExistingHousePriorityWithoutAnExactStreetInterpretation()
    {
        using SearchMap map = new();
        map.Add(1, "Street", "8 Марта", "Минск", "", "8", "марта", "минск", "\u001f8 марта");
        map.Add(2, "House", "8 Марта", "Минск", "8", "8", "марта", "минск", "\u001e8");
        PlaceSearchResponse response = await map.Search.SearchAsync("8", CancellationToken.None);
        Assert.Equal("2", response.Results[0].SourceId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CompleteAddressEntersBeforeCrowdedSameNumberLongerStreetNames(
        bool literalStreet, bool mappedAlias)
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                string suffix = (1000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture);
                seed.Add(index, "House", "8 Марта Северная " + suffix, "Минск", "8",
                    "8", "марта", "северная", suffix, "минск", "\u001e8");
            }
        });
        string targetName = mappedAlias ? "Восьмого Марта" : "8 Марта";
        map.Add(998, "House", targetName, "Минск", "8", "8", "марта", "восьмого", "минск", "\u001e8");
        map.Add(999, "Street", targetName, "Минск", "", "8", "марта", "восьмого", "минск",
            "\u001f8 марта", "\u001fвосьмого марта");
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\",\"Минск\"]' WHERE id IN(998,999);");
        if (literalStreet)
        {
            map.Add(1000, "Street", "8 Марта 8", "Минск", "", "8", "марта", "минск", "\u001f8 марта");
        }

        foreach (string query in new[] { "Минск 8 Марта 8", "8 Минск Марта 8" })
        {
            PlaceSearchResponse response = await map.Search.SearchAsync(query, CancellationToken.None);
            Assert.Equal("998", response.Results[0].SourceId);
            Assert.Equal(PlaceKind.House, response.Results[0].Kind);
            Assert.Equal(PlaceSearchLimits.ResultCount, response.Results.Count);
            if (literalStreet)
            {
                Assert.Equal("1000", response.Results[1].SourceId);
            }
        }
        Assert.Equal("999", (await map.Search.SearchAsync("Минск 8 Марта", CancellationToken.None)).Results[0].SourceId);
    }

    [Fact]
    public async Task PrimaryAddressUsesMappedLocalityWithoutRequiringASeparateStreet()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                string suffix = (1000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture);
                seed.Add(index, "House", "8 Марта Северная " + suffix, "Минск, Центральный район", "8",
                    "8", "марта", "северная", suffix, "минск", "центральный", "район", "\u001e8");
            }
        });
        map.Add(999, "House", "8 Марта", "Минск, Центральный район", "8",
            "8", "марта", "минск", "центральный", "район", "\u001e8");
        foreach (string query in new[] { "Минск 8 Марта 8", "8 Марта 8", "Центральный район Минск 8 Марта 8" })
        {
            Assert.Equal("999", (await map.Search.SearchAsync(query, CancellationToken.None)).Results[0].SourceId);
        }
    }

    [Fact]
    public async Task AddressAliasCannotBorrowAnotherTownStreetThroughASharedDistrict()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                seed.Add(index, "House", "Восьмого Марта", "Минск, Центральный район", "8",
                    "восьмого", "марта", "8", "минск", "центральный", "район", "\u001e8");
            }
        });
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\",\"Минск\",\"Центральный район\"]';");
        map.Add(998, "Street", "Восьмого Марта", "Ивье, Центральный район", "",
            "восьмого", "марта", "8", "ивье", "центральный", "район", "\u001fвосьмого марта", "\u001f8 марта");
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\",\"Ивье\",\"Центральный район\"]' WHERE id=998;");
        map.Add(999, "House", "8 Марта", "Минск, Центральный район", "8",
            "8", "марта", "минск", "центральный", "район", "\u001e8");
        Assert.Equal("999", (await map.Search.SearchAsync("Минск 8 Марта 8", CancellationToken.None)).Results[0].SourceId);
    }

    [Fact]
    public async Task AddressAliasRequiresCompletePrimaryNameMultiplicity()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                seed.Add(index, "House", "8 Марта 8", "Минск", "8", "8", "марта", "лесная", "минск", "\u001e8");
            }
        });
        map.Execute("UPDATE search_places SET names='[\"8 Марта 8\",\"Лесная\",\"Минск\"]';");
        map.Add(997, "Street", "8 Марта", "Минск", "", "8", "марта", "лесная", "минск", "\u001f8 марта", "\u001fлесная");
        map.Execute("UPDATE search_places SET names='[\"8 Марта\",\"Лесная\",\"Минск\"]' WHERE id=997;");
        map.Add(998, "Street", "Лесная 8", "Минск", "", "лесная", "8", "минск", "\u001f8 лесная");
        map.Add(999, "House", "Лесная", "Минск", "8", "лесная", "8", "минск", "\u001e8");
        Assert.Equal("999", (await map.Search.SearchAsync("Минск Лесная 8", CancellationToken.None)).Results[0].SourceId);
    }

    [Fact]
    public async Task PrimaryAddressCanUseAnIndexedSettlementAliasWithoutAStreetRow()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                string suffix = (1000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture);
                seed.Add(index, "House", "Садовая Северная " + suffix, "Минск", "8",
                    "садовая", "северная", suffix, "минск", "мінск", "8", "\u001e8");
            }
        });
        map.Add(998, "Settlement", "Минск", "", "", "минск", "мінск", "\u001fминск", "\u001fмінск");
        map.Execute("UPDATE search_places SET names='[\"Минск\",\"Мінск\"]' WHERE id=998;");
        map.Add(999, "House", "Садовая", "Минск", "8", "садовая", "минск", "мінск", "8", "\u001e8");
        Assert.Equal("999", (await map.Search.SearchAsync("Мінск Садовая 8", CancellationToken.None)).Results[0].SourceId);
    }

    [Fact]
    public async Task SettlementAliasCannotCrossKnownDistrictBeforeTheAddressLimit()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                seed.Add(index, "House", "Садовая", "Заря, Восточная область", "8",
                    "садовая", "заря", "восточная", "область", "8", "\u001e8");
            }
        });
        map.Add(900, "Settlement", "Заря", "Восточная область", "", "заря", "восточная", "область", "\u001fзаря");
        map.Add(901, "Settlement", "Заря", "Южная область", "", "заря", "восточная", "южная", "область", "\u001fзаря", "\u001fвосточная");
        map.Execute("UPDATE search_places SET names='[\"Заря\",\"Восточная\",\"Южная область\"]' WHERE id=901;");
        map.Add(999, "House", "Садовая", "Заря, Южная область", "8",
            "садовая", "заря", "южная", "область", "восточная", "8", "\u001e8");
        Assert.Equal("999", (await map.Search.SearchAsync("Восточная Садовая 8", CancellationToken.None)).Results[0].SourceId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreetAliasCannotCrossKnownDistrictViaANameOrLocalityAlias(bool localityAlias)
    {
        using SearchMap map = new();
        string town = localityAlias ? "Зоря" : "Заря";
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                seed.Add(index, "House", "Восьмого Марта", town + ", Восточная область", "8",
                    "восьмого", "марта", "8", "заря", "зоря", "восточная", "область", "\u001e8");
            }
        });
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\",\"Заря\",\"Зоря\",\"Восточная область\"]';");
        map.Add(900, "Street", "Восьмого Марта", "Заря, Южная область", "",
            "восьмого", "марта", "8", "заря", "южная", "область", "\u001fвосьмого марта", "\u001f8 марта");
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\",\"Заря\",\"Южная область\"]' WHERE id=900;");
        map.Add(901, "Settlement", "Заря", "Южная область", "", "заря", "зоря", "южная", "область", "\u001fзаря", "\u001fзоря");
        map.Execute("UPDATE search_places SET names='[\"Заря\",\"Зоря\",\"Южная область\"]' WHERE id=901;");
        map.Add(999, "House", "8 Марта", town + ", Восточная область", "8",
            "8", "марта", "заря", "зоря", "восточная", "область", "\u001e8");
        Assert.Equal("999", (await map.Search.SearchAsync(town + " 8 Марта 8", CancellationToken.None)).Results[0].SourceId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AddressStreetAndLocalityAliasesUseCompatibleDistrictEvidence(bool extraSuburb, bool localityAlias)
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                string suffix = (1000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture);
                seed.Add(index, "House", "8 Марта Северная " + suffix, "Мінск, Центральный район", "8",
                    "8", "марта", "северная", suffix, "мінск", "минск", "центральный", "район", "\u001e8");
            }
        });
        map.Add(997, "Settlement", "Минск", "Центральный район", "", "минск", "мінск", "центральный", "район", "\u001fминск", "\u001fмінск");
        map.Execute("UPDATE search_places SET names='[\"Минск\",\"Мінск\",\"Центральный район\"]' WHERE id=997;");
        map.Add(998, "Street", "Восьмого Марта", "Минск, Центральный район", "",
            "восьмого", "8", "марта", "минск", "мінск", "центральный", "район", "\u001fвосьмого марта", "\u001f8 марта");
        string town = localityAlias ? "Мінск" : "Минск";
        string context = town + (extraSuburb ? ", Заречье, Центральный район" : ", Центральный район");
        map.Add(999, "House", "Восьмого Марта", context, "8",
            "восьмого", "8", "марта", "минск", "мінск", "центральный", "район", "\u001e8");
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\",\"Минск\",\"Мінск\",\"Центральный район\"]' WHERE id IN(998,999);");
        foreach (string query in new[] { "Минск 8 Марта 8", "8 МАРТА МІНСК 8" })
        {
            Assert.Equal("999", (await map.Search.SearchAsync(query, CancellationToken.None)).Results[0].SourceId);
        }
    }

    [Fact]
    public async Task EquallyDetailedConflictingSuburbsCannotSupplyAnAddressAlias()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                seed.Add(index, "House", "Восьмого Марта", "Минск, Заречье, Центральный район", "8",
                    "восьмого", "марта", "8", "минск", "заречье", "центральный", "район", "\u001e8");
            }
        });
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\",\"Минск\",\"Заречье\",\"Центральный район\"]';");
        map.Add(998, "Street", "Восьмого Марта", "Минск, Северный, Центральный район", "",
            "восьмого", "марта", "8", "минск", "северный", "центральный", "район", "\u001fвосьмого марта", "\u001f8 марта");
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\",\"Минск\",\"Северный\",\"Центральный район\"]' WHERE id=998;");
        map.Add(999, "House", "8 Марта", "Минск, Заречье, Центральный район", "8",
            "8", "марта", "минск", "заречье", "центральный", "район", "\u001e8");
        Assert.Equal("999", (await map.Search.SearchAsync("Минск 8 Марта 8", CancellationToken.None)).Results[0].SourceId);
    }

    [Fact]
    public async Task ConflictingParentTokensCannotPromoteAnUnprovenAliasAddress()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                seed.Add(index, "House", "Восьмого Марта", "Городок, Центр, Южный", "8",
                    "восьмого", "марта", "8", "городок", "гарадок", "центр", "южный", "северный", "\u001e8");
            }
        });
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\",\"Городок\",\"Гарадок\",\"Северный\"]';");
        map.Add(900, "Street", "Восьмого Марта", "Городок, Центр, Южный", "",
            "восьмого", "марта", "8", "городок", "гарадок", "центр", "южный", "\u001fвосьмого марта", "\u001f8 марта");
        map.Execute("UPDATE search_places SET names='[\"Восьмого Марта\",\"8 Марта\"]' WHERE id=900;");
        map.Add(901, "Settlement", "Городок", "Центр, Южный", "", "городок", "гарадок", "\u001fгородок", "\u001fгарадок");
        map.Add(902, "Settlement", "Городок", "Центр, Северный", "", "городок", "гарадок", "\u001fгородок", "\u001fгарадок");
        map.Execute("UPDATE search_places SET names='[\"Городок\",\"Гарадок\"]' WHERE id IN(901,902);");
        map.Add(999, "House", "8 Марта", "Городок, Центр, Северный", "8",
            "8", "марта", "городок", "гарадок", "центр", "северный", "\u001e8");
        Assert.Equal("999", (await map.Search.SearchAsync("Гарадок Северный 8 Марта 8", CancellationToken.None)).Results[0].SourceId);
    }

    [Fact]
    public async Task WholeParentsConsumeRepeatedTokensOnceAndPreserveCorpusAndLiteralStreet()
    {
        using SearchMap map = new();
        map.Add(1, "Settlement", "Городок", "Новый район, Новый округ", "",
            "городок", "гарадок", "новый", "район", "округ", "\u001fгородок", "\u001fгарадок");
        map.Execute("UPDATE search_places SET names='[\"Городок\",\"Гарадок\"]' WHERE id=1;");
        map.Add(2, "House", "Лесная", "Городок, Новый район, Новый округ", "12Ак2",
            "лесная", "городок", "гарадок", "новый", "район", "округ", "12ак2", "\u001e12ак2");
        map.Add(3, "Street", "Лесная 12Ак2", "Гарадок, Новый район округ", "",
            "лесная", "12ак2", "гарадок", "новый", "район", "округ", "\u001f12ак2 лесная");
        Assert.Equal("2", (await map.Search.SearchAsync("Гарадок Новый район Новый округ Лесная 12А корп. 2", CancellationToken.None)).Results[0].SourceId);
        Assert.Equal("3", (await map.Search.SearchAsync("Гарадок Новый район округ Лесная 12А корп. 2", CancellationToken.None)).Results[0].SourceId);
    }

    [Fact]
    public async Task ExactHouseNumberWithExactContextPrecedesContextPrefixMatches()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                seed.Add(index, "House", "8 Марта", "Минская область", "8", "8", "марта", "минская", "\u001e8");
            }
        });

        map.Add(999, "House", "8 Марта", "Минск", "8", "8", "марта", "минск", "\u001e8");
        PlaceSearchResponse result = await map.Search.SearchAsync("8 Марта 8 Минск", CancellationToken.None);
        Assert.Equal("999", result.Results[0].SourceId);
        Assert.Equal(PlaceSearchLimits.ResultCount, result.Results.Count);
    }

    [Fact]
    public async Task ContextIntersectionPrecedesCandidateCap()
    {
        using SearchMap map = new();
        map.Seed(seed =>
        {
            for (int index = 1; index <= PlaceSearchLimits.CandidateCount + 5; index++)
            {
                seed.Add(index, "Street", "Садовая", "Лагойск", "", "садовая", "лагойск");
            }
        });

        map.Add(200, "Street", "Садовая", "Мінск", "", "садовая", "мінск");
        Assert.Equal("Мінск", Assert.Single((await map.Search.SearchAsync("сад мін",
            CancellationToken.None)).Results).Context);
        PlaceSearchResponse broad = await map.Search.SearchAsync("сад", CancellationToken.None);
        Assert.Equal(PlaceSearchLimits.ResultCount, broad.Results.Count);
        PlaceSearchResponse repeated = await map.Search.SearchAsync("сад", CancellationToken.None);
        Assert.Equal(broad.Results.Select(x => x.SourceId), repeated.Results.Select(x => x.SourceId));
    }

    [Fact]
    public async Task EmptyOversizedAndCancelledQueriesDoNotEnumeratePlaces()
    {
        using SearchMap map = new();
        map.Add(1, "Settlement", "Мінск", "", "", "мінск");
        Assert.Empty((await map.Search.SearchAsync("  вул. №  ", CancellationToken.None)).Results);
        Assert.Empty((await map.Search.SearchAsync(new string('а', PlaceSearchLimits.QueryLength + 1),
            CancellationToken.None)).Results);
        Assert.Empty((await map.Search.SearchAsync(string.Join(' ', Enumerable.Repeat("мінск",
            PlaceSearchLimits.QueryTokens + 1)), CancellationToken.None)).Results);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            map.Search.SearchAsync("мінск", new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData("садлвая мін", "Садовая")]
    [InlineData("саодвая мін", "Садовая")]
    [InlineData("садвая мін", "Садовая")]
    [InlineData("садоовая мін", "Садовая")]
    public async Task OneEditFallbackReturnsOnlyMappedStreetInMatchingContext(string query, string expected)
    {
        using SearchMap map = new();
        map.Add(1, "Street", "Садовая", "Мінск", "", "садовая", "мінск");
        map.Add(2, "Street", "Садовая", "Лагойск", "", "садовая", "лагойск");
        PlaceSearchResult result = Assert.Single((await map.Search.SearchAsync(query,
            CancellationToken.None)).Results);
        Assert.Equal(expected, result.Name);
        Assert.Equal("Мінск", result.Context);
    }

    [Theory]
    [InlineData("садллваа")]
    [InlineData("содок")]
    [InlineData("садовая 123456")]
    public async Task FallbackDoesNotCorrectTwoEditsShortTermsOrHouseNumbers(string query)
    {
        using SearchMap map = new();
        map.Add(1, "Street", "Садовая", "Мінск", "", "садовая", "мінск");
        map.Add(2, "Settlement", "Садок", "", "", "садок");
        map.Add(3, "House", "Садовая", "Мінск", "123457", "садовая", "мінск", "123457");
        Assert.Empty((await map.Search.SearchAsync(query, CancellationToken.None)).Results);
    }

    [Fact]
    public async Task FallbackDoesNotExpandExistingPrefixResults()
    {
        using SearchMap map = new();
        map.Add(1, "Settlement", "Садовая", "", "", "садовая");
        map.Add(2, "Settlement", "Садлвая", "", "", "садлвая");
        Assert.Equal("Садовая", Assert.Single((await map.Search.SearchAsync("садова",
            CancellationToken.None)).Results).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrefixIntersectionUsesBothBTreesWithoutTemporarySort(bool streetsOnly)
    {
        using SearchMap map = new();
        using SqliteConnection connection = map.Open();
        connection.CreateFunction<long, string, string, string, string?, bool>("exact_street",
            static (_, _, _, _, _) => true, isDeterministic: true);
        connection.CreateFunction<string, string>("own_name", static value => value, isDeterministic: true);
        connection.CreateFunction<string, string>("primary_locality", static value => value, isDeterministic: true);
        connection.CreateFunction<string, string, string, bool>("compatible_locality_parents",
            static (_, _, _) => true, isDeterministic: true);
        connection.CreateFunction<string, string, string, string?, string, string, string, string?, bool>("exact_street_locality",
            static (_, _, _, _, _, _, _, _) => true, isDeterministic: true);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + SqlitePlaceSearch.CandidateSql(2,
            streetsOnly ? SqlitePlaceSearch.AllTermsRequired : 0, exact: streetsOnly, includeHouses: false,
            priorCount: 1, variantCount: streetsOnly ? 2 : 0, streetsOnly: streetsOnly);
        if (streetsOnly)
        {
            command.Parameters.AddWithValue("$variant0", "\u001fсад");
            command.Parameters.AddWithValue("$variant1", "\u001fмін сад");
        }
        command.Parameters.AddWithValue("$prior0", 1);
        command.Parameters.AddWithValue("$term0", "сад");
        command.Parameters.AddWithValue("$end0", "сад\uffff");
        command.Parameters.AddWithValue("$term1", "мін");
        command.Parameters.AddWithValue("$end1", "мін\uffff");
        command.Parameters.AddWithValue("$limit", PlaceSearchLimits.CandidateCount);
        using SqliteDataReader reader = command.ExecuteReader();
        List<string> plan = [];
        while (reader.Read())
        {
            plan.Add(reader.GetString(3));
        }

        Assert.Contains(plan, step => step.Contains("SEARCH seed USING PRIMARY KEY", StringComparison.Ordinal));
        Assert.Contains(plan, step => step.Contains("SEARCH term USING COVERING INDEX search_tokens_by_place",
            StringComparison.Ordinal));
        Assert.DoesNotContain(plan, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    [Fact]
    public void CompleteAddressAdmissionUsesIndexedCanonicalStreetAndLocalityWitnesses()
    {
        using SearchMap map = new();
        using SqliteConnection connection = map.Open();
        // EXPLAIN prepares the real SQL without evaluating these scalar proofs.
        connection.CreateFunction<string, string>("own_name", static value => value, isDeterministic: true);
        connection.CreateFunction<string, bool>("possible_street_name", static _ => true, isDeterministic: true);
        connection.CreateFunction<string, string>("primary_locality", static value => value, isDeterministic: true);
        connection.CreateFunction<string, string, string, bool>("compatible_locality_parents",
            static (_, _, _) => true, isDeterministic: true);
        connection.CreateFunction<string, string, bool>("same_locality", static (_, _) => true, isDeterministic: true);
        connection.CreateFunction<string, string, bool>("address_name_fits", static (_, _) => true, isDeterministic: true);
        connection.CreateFunction<string, string, string, bool>("exact_address_primary", static (_, _, _) => true, isDeterministic: true);
        connection.CreateFunction<string, string, string, string, string, string, string, string?, string, string, string, string?, bool>("exact_address_alias_locality",
            static (_, _, _, _, _, _, _, _, _, _, _, _) => true, isDeterministic: true);
        connection.CreateFunction<string, string, string, string, string, string, string, string?, bool>("exact_address_alias",
            static (_, _, _, _, _, _, _, _) => true, isDeterministic: true);
        connection.CreateFunction<string, string, string, string, string, string, string?, bool>("exact_address_locality",
            static (_, _, _, _, _, _, _) => true, isDeterministic: true);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + SqlitePlaceSearch.CandidateSql(3, SqlitePlaceSearch.AllTermsRequired,
            exact: true, includeHouses: true, priorCount: 1, variantCount: 2, completeAddress: true);
        command.Parameters.AddWithValue("$prior0", 0);
        command.Parameters.AddWithValue("$variant0", "\u001e8");
        command.Parameters.AddWithValue("$variant1", "\u001e12");
        command.Parameters.AddWithValue("$term0", "минск");
        command.Parameters.AddWithValue("$term1", "8");
        command.Parameters.AddWithValue("$term2", "марта");
        command.Parameters.AddWithValue("$limit", PlaceSearchLimits.CandidateCount);
        using SqliteDataReader reader = command.ExecuteReader();
        List<string> plan = [];
        while (reader.Read())
        {
            plan.Add(reader.GetString(3));
        }
        Assert.Contains(plan, step => step.Contains("SEARCH seed USING PRIMARY KEY (token=?)", StringComparison.Ordinal));
        Assert.Contains(plan, step => step.Contains("SEARCH street_seed USING PRIMARY KEY (token=?)", StringComparison.Ordinal));
        Assert.Contains(plan, step => step.Contains("SEARCH locality_seed USING PRIMARY KEY (token=?)", StringComparison.Ordinal));
        Assert.Contains(plan, step => step.Contains("SEARCH other_locality_seed USING PRIMARY KEY (token=?)", StringComparison.Ordinal));
        Assert.Contains(plan, step => step.Contains("SEARCH matching_name USING COVERING INDEX search_tokens_by_place", StringComparison.Ordinal));
        Assert.Contains(plan, step => step.Contains("USING COVERING INDEX search_tokens_by_place", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TypedHouseAndTypoProbesUseTokenEqualityAndIndexedContext(bool typedHouse, bool exact)
    {
        using SearchMap map = new();
        using SqliteConnection connection = map.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + SqlitePlaceSearch.CandidateSql(2, typedHouse ? SqlitePlaceSearch.AllTermsRequired : 0,
            exact, includeHouses: typedHouse, priorCount: 0, variantCount: 2);
        command.Parameters.AddWithValue("$variant0", typedHouse ? "\u001e8" : "садовая");
        command.Parameters.AddWithValue("$variant1", typedHouse ? "\u001e98" : "садоваяя");
        if (typedHouse)
        {
            command.Parameters.AddWithValue("$term0", "8");
        }

        command.Parameters.AddWithValue("$term1", "мін");
        if (!exact)
        {
            if (typedHouse)
            {
                command.Parameters.AddWithValue("$end0", "8\uffff");
            }

            command.Parameters.AddWithValue("$end1", "мін\uffff");
        }
        command.Parameters.AddWithValue("$limit", PlaceSearchLimits.CandidateCount);
        using SqliteDataReader reader = command.ExecuteReader();
        List<string> plan = [];
        while (reader.Read())
        {
            plan.Add(reader.GetString(3));
        }

        Assert.Contains(plan, step => step.Contains("SEARCH seed USING PRIMARY KEY (token=?)", StringComparison.Ordinal));
        Assert.Contains(plan, step => step.Contains("SEARCH term USING COVERING INDEX search_tokens_by_place",
            StringComparison.Ordinal));
        Assert.DoesNotContain(plan, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    private sealed class SearchMap : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory().FullName;

        public SearchMap(bool indexed = true)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = indexed
                ? """
                  CREATE TABLE search_metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                  INSERT INTO search_metadata VALUES ('version','1');
                  CREATE TABLE search_places(
                      id INTEGER PRIMARY KEY, source_id TEXT UNIQUE NOT NULL, kind TEXT NOT NULL,
                      name TEXT NOT NULL, context TEXT NOT NULL, house_number TEXT NOT NULL, names TEXT NOT NULL,
                      wkb BLOB NOT NULL, minx REAL NOT NULL, miny REAL NOT NULL, maxx REAL NOT NULL, maxy REAL NOT NULL,
                      longitude REAL NOT NULL, latitude REAL NOT NULL, anchor TEXT NOT NULL);
                  CREATE TABLE search_tokens(token TEXT NOT NULL, place_id INTEGER NOT NULL,
                      PRIMARY KEY(token,place_id)) WITHOUT ROWID;
                  CREATE INDEX search_tokens_by_place ON search_tokens(place_id,token);
                  """
                : "CREATE TABLE terrain(id INTEGER PRIMARY KEY);";
            command.ExecuteNonQuery();
            Search = new SqlitePlaceSearch(_directory);
        }

        public SqlitePlaceSearch Search { get; }

        public string DatabasePath => Path.Combine(_directory, "geodata.sqlite");

        public void Seed(Action<SeedWriter> seed)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            seed(new SeedWriter(command));
            transaction.Commit();
        }

        public void Add(int id, string kind, string name, string context, string house, params string[] tokens)
        {
            using SqliteConnection connection = Open();
            using SqliteTransaction transaction = connection.BeginTransaction();
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            WritePlace(command, id, kind, name, context, house, tokens);
            transaction.Commit();
        }

        private static void WritePlace(SqliteCommand command, int id, string kind, string name, string context, string house, string[] tokens)
        {
            command.CommandText = """
                INSERT INTO search_places VALUES($id, $id, $kind, $name, $context, $house, '[]',
                    X'01010000000000000000003B400000000000804A40', 27, 53, 27, 53, 27, 53, '');
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$context", context);
            command.Parameters.AddWithValue("$house", house);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
            command.CommandText = "INSERT INTO search_tokens VALUES($token, $id);";
            command.Parameters.AddWithValue("$id", id);
            SqliteParameter token = command.Parameters.Add("$token", SqliteType.Text);
            foreach (string value in tokens)
            {
                token.Value = value;
                command.ExecuteNonQuery();
            }
        }

        public void Execute(string sql)
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public SqliteConnection Open()
        {
            SqliteConnection connection = new(new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Pooling = false
            }.ToString());
            connection.Open();
            return connection;
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);

        public sealed class SeedWriter(SqliteCommand command)
        {
            public void Add(int id, string kind, string name, string context, string house, params string[] tokens)
            {
                command.Parameters.Clear();
                WritePlace(command, id, kind, name, context, house, tokens);
            }
        }
    }
}
