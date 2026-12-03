using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CableRoutePlanner.Application;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace CableRoutePlanner.Persistence;

public sealed class SqlitePlaceSearch : IPlaceSearch
{
    private const string IndexVersion = "1";
    private const char OwnNameTokenPrefix = '\u001f';
    private const char HouseNumberTokenPrefix = '\u001e';
    internal const int AllTermsRequired = -1;
    private const string PlaceTokenIndex = "search_tokens_by_place";
    private const int SeedCardinalityProbeLimit = 512;
    private const int ProgressInstructionInterval = 1_000;
    private const int SqliteInterrupted = 9;
    private const int MinimumTypoTokenLength = 6;
    private const int MaximumTypoTokenLength = 24;
    private const int MaximumTypoVariants = 2_048;
    private const int VariantBatchSize = 400;
    private const string CyrillicAlphabet = "абвгдежзіийклмнопрстуўфхцчшщъыьэюя";
    private const string LatinAlphabet = "abcdefghijklmnopqrstuvwxyz";
    private const int MaximumGeometryBytes = 8 * 1024 * 1024;
    private static readonly Regex Corpus = new(
        @"(?<=\d)(?<suffix>[\p{L}\p{Nl}\p{No}])?\s*(?:корпус|корп|[кk])\.?\s*(?=\d)",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Token = new(
        @"[\p{L}\p{N}]+(?:/(?=\d)[\p{L}\p{N}]+)*",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private readonly string _databasePath;

    public SqlitePlaceSearch(string dataDirectory) =>
        _databasePath = Path.Combine(dataDirectory, "geodata.sqlite");

    public Task<PlaceSearchResponse> SearchAsync(string query, CancellationToken cancellationToken) =>
        Task.Run(() => Search(query, cancellationToken), cancellationToken);

    private PlaceSearchResponse Search(string query, CancellationToken cancellationToken)
    {
        if (!File.Exists(_databasePath))
        {
            return new(PlaceSearchAvailability.MissingIndex, []);
        }

        using SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());

        try
        {
            connection.Open();
            raw.sqlite3_progress_handler(connection.Handle, ProgressInstructionInterval,
                static state => state is CancellationToken { IsCancellationRequested: true } ? 1 : 0, cancellationToken);
            PlaceSearchAvailability availability = ReadAvailability(connection);
            string[] terms = query.Length <= PlaceSearchLimits.QueryLength ? Normalize(query) : [];
            if (availability != PlaceSearchAvailability.Available || terms.Length is 0 or > PlaceSearchLimits.QueryTokens)
            {
                return new(availability, []);
            }

            List<Candidate> candidates = [];
            string[] distinctTerms = terms.Distinct(StringComparer.Ordinal).ToArray();
            string[] numberTerms = distinctTerms.Where(term => char.IsDigit(term[0])).ToArray();
            bool includeHouses = numberTerms.Length > 0;
            int seed = 0;
            if (includeHouses)
            {
                string[] ownNameKeys = OwnNameVariants(distinctTerms);
                AddStreetCandidates(connection, distinctTerms, terms, ownNameKeys, candidates, cancellationToken);
                if (terms.Length > 1)
                {
                    RegisterAddressFunctions(connection, terms, ownNameKeys);
                    AddExactHouseCandidates(connection, distinctTerms, numberTerms, exact: true, candidates, cancellationToken,
                        completeAddress: true);
                }
            }

            if (candidates.Count < PlaceSearchLimits.CandidateCount)
            {
                string ownName = OwnNameSignature(distinctTerms);
                AddCandidates(connection, [ownName], 0, MatchTier.OwnName, includeHouses: false, candidates, cancellationToken);
            }

            if (includeHouses && candidates.Count < PlaceSearchLimits.CandidateCount)
            {
                AddExactHouseCandidates(connection, distinctTerms, numberTerms, exact: true, candidates, cancellationToken);
            }

            if (includeHouses && candidates.Count < PlaceSearchLimits.CandidateCount)
            {
                AddExactHouseCandidates(connection, distinctTerms, numberTerms, exact: false, candidates, cancellationToken);
            }

            if (candidates.Count < PlaceSearchLimits.CandidateCount)
            {
                seed = SelectSeed(connection, distinctTerms);
                AddCandidates(connection, distinctTerms, seed, MatchTier.ExactTokens, includeHouses, candidates, cancellationToken);
            }

            if (candidates.Count < PlaceSearchLimits.CandidateCount)
            {
                AddCandidates(connection, distinctTerms, seed, MatchTier.Prefix, includeHouses, candidates, cancellationToken);
            }

            if (candidates.Count == 0)
            {
                AddTypoCandidates(connection, distinctTerms, seed, includeHouses, candidates, cancellationToken);
            }

            return new(availability, ReadResults(connection, candidates, terms, cancellationToken));
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == SqliteInterrupted
            && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(null, exception, cancellationToken);
        }
        catch (JsonException)
        {
            return new(PlaceSearchAvailability.UnsupportedIndex, []);
        }
        catch (SqliteException)
        {
            return new(PlaceSearchAvailability.UnsupportedIndex, []);
        }
    }

    private static PlaceSearchAvailability ReadAvailability(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM sqlite_schema
            WHERE type='table' AND name IN ('search_metadata', 'search_places', 'search_tokens');
            """;
        object? count = command.ExecuteScalar();
        if (count is 0L)
        {
            return PlaceSearchAvailability.MissingIndex;
        }

        if (count is not 3L)
        {
            return PlaceSearchAvailability.UnsupportedIndex;
        }

        command.CommandText = "SELECT value FROM search_metadata WHERE key='version';";
        if (command.ExecuteScalar() is not IndexVersion)
        {
            return PlaceSearchAvailability.UnsupportedIndex;
        }

        command.CommandText = """
            SELECT count(*) FROM pragma_table_info('search_tokens')
            WHERE (name='token' AND pk=1) OR (name='place_id' AND pk=2);
            """;
        if (command.ExecuteScalar() is not 2L)
        {
            return PlaceSearchAvailability.UnsupportedIndex;
        }

        command.CommandText = """
            SELECT count(*) FROM pragma_index_info('search_tokens_by_place')
            WHERE (seqno=0 AND name='place_id') OR (seqno=1 AND name='token');
            """;
        if (command.ExecuteScalar() is not 2L)
        {
            return PlaceSearchAvailability.UnsupportedIndex;
        }

        // Compile the required projection even for an empty query.
        command.CommandText = """
            SELECT id, source_id, kind, name, context, house_number, names, wkb, minx, miny, maxx, maxy,
                   longitude, latitude, anchor FROM search_places LIMIT 0;
            """;
        using SqliteDataReader reader = command.ExecuteReader();
        return PlaceSearchAvailability.Available;
    }

    private static int SelectSeed(SqliteConnection connection, string[] terms)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM (
                SELECT token FROM search_tokens WHERE token >= $lower AND token < $upper LIMIT $limit
            );
            """;
        SqliteParameter lower = command.Parameters.Add("$lower", SqliteType.Text);
        SqliteParameter upper = command.Parameters.Add("$upper", SqliteType.Text);
        command.Parameters.AddWithValue("$limit", SeedCardinalityProbeLimit);
        int best = 0;
        long bestCount = long.MaxValue;
        for (int index = 0; index < terms.Length; index++)
        {
            lower.Value = terms[index];
            upper.Value = terms[index] + '\uffff';
            long count = (long)command.ExecuteScalar()!;
            if (count < bestCount || (count == bestCount && terms[index].Length > terms[best].Length))
            {
                best = index;
                bestCount = count;
            }
        }

        return best;
    }

    internal static string CandidateSql(int count, int seed, bool exact, bool includeHouses, int priorCount,
        int variantCount = 0, bool streetsOnly = false, bool completeAddress = false)
    {
        StringBuilder sql = new("""
            SELECT place.id, place.source_id, place.kind, place.name, place.context, place.house_number, place.names
            FROM search_tokens AS seed
            CROSS JOIN search_places AS place ON place.id=seed.place_id
            WHERE
            """);
        if (variantCount == 0)
        {
            sql.Append(' ').Append(Range("seed", seed, exact));
        }
        else
        {
            sql.Append(" seed.token IN (");
            sql.AppendJoin(", ", Enumerable.Range(0, variantCount).Select(VariantParameter));
            sql.Append(')');
        }
        for (int index = 0; index < count; index++)
        {
            if (index != seed)
            {
                sql.Append(CultureInfo.InvariantCulture, $"""
                     AND EXISTS (SELECT 1 FROM search_tokens AS term INDEXED BY {PlaceTokenIndex}
                         WHERE term.place_id=seed.place_id AND {Range("term", index, exact)})
                    """);
            }
        }

        // A place can have several variants with the same prefix. Stream only its
        // lexically first matching seed token, keeping the token-first index order.
        if (!exact && variantCount == 0)
        {
            sql.Append(CultureInfo.InvariantCulture, $"""
                 AND seed.token = (SELECT term.token FROM search_tokens AS term INDEXED BY {PlaceTokenIndex}
                     WHERE term.place_id=seed.place_id AND {Range("term", seed, exact)}
                     ORDER BY term.token LIMIT 1)
                """);
        }

        if (streetsOnly)
        {
            sql.Append(" AND place.kind = 'Street'");
            sql.Append(" AND seed.token = (SELECT own.token FROM search_tokens AS own INDEXED BY ");
            sql.Append(PlaceTokenIndex).Append(" WHERE own.place_id=seed.place_id AND own.token IN (");
            sql.AppendJoin(", ", Enumerable.Range(0, variantCount).Select(VariantParameter));
            sql.Append(" ) ORDER BY own.token LIMIT 1)");
            sql.Append(CultureInfo.InvariantCulture, $"""
                 AND exact_street(place.id, place.name, place.context, place.names,
                     (SELECT group_concat(own.token, char(10)) FROM search_tokens AS own INDEXED BY {PlaceTokenIndex}
                      WHERE own.place_id=seed.place_id AND own.token >= char(31) AND own.token < char(31) || char(65535)))
                """);
        }
        else if (!includeHouses)
        {
            sql.Append(" AND place.kind <> 'House'");
        }

        if (completeAddress)
        {
            sql.Append(CultureInfo.InvariantCulture, $"""
                 AND place.kind = 'House' AND CASE
                 WHEN exact_address_primary(place.name, place.context, place.house_number) THEN 1
                 ELSE EXISTS (
                     SELECT 1 FROM search_tokens AS street_seed
                     CROSS JOIN search_places AS street ON street.id=street_seed.place_id
                     WHERE street_seed.token=own_name(place.name) AND street.kind='Street'
                       AND CASE WHEN EXISTS (SELECT 1 FROM search_tokens AS matching_name INDEXED BY {PlaceTokenIndex}
                           WHERE matching_name.place_id=street.id AND matching_name.token >= char(31)
                             AND matching_name.token < char(31) || char(65535) AND possible_street_name(matching_name.token))
                       THEN (same_locality(place.context, street.context) OR EXISTS (
                           SELECT 1 FROM search_tokens AS locality_seed
                           CROSS JOIN search_places AS locality ON locality.id=locality_seed.place_id
                           WHERE locality_seed.token=own_name(primary_locality(place.context)) AND locality.kind='Settlement'
                             AND EXISTS (SELECT 1 FROM search_tokens AS locality_alias INDEXED BY {PlaceTokenIndex}
                                 WHERE locality_alias.place_id=locality.id
                                   AND locality_alias.token=own_name(primary_locality(street.context)))
                             AND coherent_locality(locality.name, locality.context, locality.names, {OwnNameTokensSql("locality")},
                                 place.context, street.context)))
                       AND exact_address_alias(place.name, place.context, place.house_number, place.names,
                           street.name, street.context, street.names, {OwnNameTokensSql("street")}) ELSE 0 END)
                 OR (address_name_fits(place.name, place.house_number) AND EXISTS (
                     SELECT 1 FROM search_tokens AS locality_seed
                     CROSS JOIN search_places AS locality ON locality.id=locality_seed.place_id
                     WHERE locality_seed.token=own_name(primary_locality(place.context)) AND locality.kind='Settlement'
                       AND exact_address_locality(place.name, place.context, place.house_number,
                           locality.name, locality.context, locality.names, {OwnNameTokensSql("locality")}))) END
                """);
        }

        if (priorCount > 0)
        {
            sql.Append(" AND seed.place_id NOT IN (");
            sql.AppendJoin(", ", Enumerable.Range(0, priorCount).Select(PriorParameter));
            sql.Append(')');
        }

        sql.Append(" ORDER BY seed.token, seed.place_id LIMIT $limit;");
        return sql.ToString();
    }

    private static string OwnNameTokensSql(string alias) => string.Create(CultureInfo.InvariantCulture, $"""
        (SELECT group_concat(own.token, char(10)) FROM search_tokens AS own INDEXED BY {PlaceTokenIndex}
         WHERE own.place_id={alias}.id AND own.token >= char(31) AND own.token < char(31) || char(65535))
        """);

    private static string Range(string alias, int index, bool exact) => exact
        ? string.Create(CultureInfo.InvariantCulture, $"{alias}.token = $term{index}")
        : string.Create(CultureInfo.InvariantCulture, $"{alias}.token >= $term{index} AND {alias}.token < $end{index}");

    private static string PriorParameter(int index) => string.Create(CultureInfo.InvariantCulture, $"$prior{index}");

    private static string VariantParameter(int index) => string.Create(CultureInfo.InvariantCulture, $"$variant{index}");

    private static void AddCandidates(SqliteConnection connection, string[] terms, int seed, MatchTier match, bool includeHouses,
        List<Candidate> candidates, CancellationToken cancellationToken)
    {
        bool exact = match != MatchTier.Prefix;
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = CandidateSql(terms.Length, seed, exact, includeHouses, candidates.Count);
        BindCandidateFilters(command, terms, exact, candidates);
        ReadCandidates(command, match, candidates, cancellationToken);
    }

    private static void AddStreetCandidates(SqliteConnection connection,
        string[] distinctTerms, string[] terms, string[] ownNameKeys, List<Candidate> candidates, CancellationToken cancellationToken)
    {
        string[] sortedQuery = terms.OrderBy(term => term, StringComparer.Ordinal).ToArray();
        Dictionary<long, StreetInterpretation> interpretations = [];
        connection.CreateFunction<long, string, string, string, string?, bool>("exact_street",
            (id, name, context, aliases, ownNames) =>
            {
                if (interpretations.ContainsKey(id))
                {
                    return true;
                }
                StreetInterpretation interpretation = ReadStreetInterpretation(name, context, aliases, ownNames);
                if (!interpretation.Names.Any(alias => SameTokens(Normalize(alias), sortedQuery)
                    || interpretation.Contexts.Any(locality => SameTokens(Normalize(alias).Concat(Normalize(locality)), sortedQuery))))
                {
                    return false;
                }
                interpretations.Add(id, interpretation);
                return true;
            }, isDeterministic: true);

        // At most 2^12-1 exact own-name keys, batched under SQLite's parameter
        // limit. Metadata validation follows indexed own-name/context matches,
        // before LIMIT; longer names cannot consume the exact-street slots.
        foreach (string[] batch in ownNameKeys.Chunk(VariantBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = CandidateSql(distinctTerms.Length, AllTermsRequired, exact: true,
                includeHouses: false, candidates.Count, batch.Length, streetsOnly: true);
            BindCandidateFilters(command, distinctTerms, exact: true, candidates);
            command.Parameters["$limit"].Value = PlaceSearchLimits.ResultCount - candidates.Count;
            for (int index = 0; index < batch.Length; index++)
            {
                command.Parameters.AddWithValue(VariantParameter(index), batch[index]);
            }
            ReadCandidates(command, MatchTier.ExactTokens, candidates, cancellationToken);
            if (candidates.Count == PlaceSearchLimits.ResultCount)
            {
                break;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        for (int index = 0; index < candidates.Count; index++)
        {
            candidates[index] = candidates[index] with { ExactStreet = true };
        }
    }

    private static string[] OwnNameVariants(string[] distinctTerms)
    {
        string[] orderedTerms = distinctTerms.OrderBy(term => term, StringComparer.Ordinal).ToArray();
        return Enumerable.Range(1, (1 << orderedTerms.Length) - 1)
            .Select(mask => OwnNameSignature(orderedTerms.Where((_, index) => (mask & (1 << index)) != 0)))
            .OrderByDescending(value => value.Length).ThenBy(value => value, StringComparer.Ordinal).ToArray();
    }

    private static StreetInterpretation ReadStreetInterpretation(string name, string context, string rawAliases, string? rawOwnNames)
    {
        string[] aliases = ReadAliases(rawAliases);
        HashSet<string> ownNames = new((rawOwnNames ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        string[] names = aliases.Where(alias => ownNames.Contains(OwnNameSignature(Normalize(alias))))
            .Prepend(name).Distinct(StringComparer.Ordinal).ToArray();
        string[] contexts = aliases.Where(alias => !ownNames.Contains(OwnNameSignature(Normalize(alias))))
            .Prepend(context).Distinct(StringComparer.Ordinal).ToArray();
        return new(names, contexts, ownNames);
    }

    private static string[] ReadAliases(string rawAliases) =>
        (JsonSerializer.Deserialize<string?[]>(rawAliases) ?? []).OfType<string>().ToArray();

    private static bool SameTokens(IEnumerable<string> tokens, string[] sortedQuery) =>
        tokens.OrderBy(term => term, StringComparer.Ordinal).SequenceEqual(sortedQuery, StringComparer.Ordinal);

    private static string OwnNameSignature(IEnumerable<string> terms) =>
        OwnNameTokenPrefix + string.Join(' ', terms.Distinct(StringComparer.Ordinal).OrderBy(term => term, StringComparer.Ordinal));

    private static void RegisterAddressFunctions(SqliteConnection connection, string[] terms, string[] ownNameKeys)
    {
        string[] sortedQuery = terms.OrderBy(term => term, StringComparer.Ordinal).ToArray();
        HashSet<string> possibleNames = new(ownNameKeys, StringComparer.Ordinal);
        connection.CreateFunction<string, bool>("possible_street_name", possibleNames.Contains, isDeterministic: true);
        connection.CreateFunction<string, string>("own_name", value => OwnNameSignature(Normalize(value)), isDeterministic: true);
        connection.CreateFunction<string, string>("primary_locality", PrimaryLocality, isDeterministic: true);
        connection.CreateFunction<string, string, bool>("same_locality", static (first, second) =>
            PrimaryLocality(first).Length > 0 && CompatibleParents(ParentContext(first), ParentContext(second))
            && SameTokens(Normalize(PrimaryLocality(first)),
                Normalize(PrimaryLocality(second)).OrderBy(value => value, StringComparer.Ordinal).ToArray()), isDeterministic: true);
        connection.CreateFunction<string, string, string, bool>("exact_address_primary", (name, context, number) =>
            MatchesAddress([name], PrimaryContexts(context), number, sortedQuery), isDeterministic: true);
        connection.CreateFunction<string, string, bool>("address_name_fits", (name, number) =>
            Normalize(number) is [string token] && RemoveTokens(terms, Normalize(name).Append(token)) is not null, isDeterministic: true);
        connection.CreateFunction<string, string, string, string?, string, string, bool>("coherent_locality",
            static (name, context, aliases, ownNames, first, second) =>
            {
                if (!CompatibleParents(ParentContext(first), context) || !CompatibleParents(ParentContext(second), context)
                    || !CompatibleParents(ParentContext(first), ParentContext(second)))
                {
                    return false;
                }
                string[] names = ProvenOwnAliases(name, context, aliases, ownNames);
                return PrimaryLocality(first).Length > 0 && PrimaryLocality(second).Length > 0
                    && names.Any(alias => SameTokens(Normalize(alias), Normalize(PrimaryLocality(first)).OrderBy(value => value, StringComparer.Ordinal).ToArray()))
                    && names.Any(alias => SameTokens(Normalize(alias), Normalize(PrimaryLocality(second)).OrderBy(value => value, StringComparer.Ordinal).ToArray()));
            }, isDeterministic: true);
        connection.CreateFunction<string, string, string, string, string, string, string, string?, bool>("exact_address_alias",
            (houseName, houseContext, number, houseAliases, streetName, streetContext, streetAliases, ownNames) =>
            {
                string[] names = ProvenOwnAliases(streetName, streetContext, streetAliases, ownNames);
                if (!CompatibleParents(ParentContext(houseContext), ParentContext(streetContext)) || !names.Any(alias => SameTokens(Normalize(alias), Normalize(houseName).OrderBy(value => value, StringComparer.Ordinal).ToArray())))
                {
                    return false;
                }
                string[] aliases = ReadAliases(houseAliases);
                string[] ownAliases = aliases.Where(alias => names.Any(name => SameTokens(Normalize(name),
                    Normalize(alias).OrderBy(value => value, StringComparer.Ordinal).ToArray())))
                    .Prepend(houseName).Distinct(StringComparer.Ordinal).ToArray();
                StreetInterpretation street = ReadStreetInterpretation(streetName, streetContext, streetAliases, ownNames);
                string[] contexts = aliases.Where(alias => street.Contexts.Any(context => SameTokens(Normalize(context),
                    Normalize(alias).OrderBy(value => value, StringComparer.Ordinal).ToArray())))
                    .Concat(PrimaryContexts(houseContext)).Append(PrimaryLocality(streetContext))
                    .Distinct(StringComparer.Ordinal).ToArray();
                return MatchesAddress(ownAliases, contexts, number, sortedQuery);
            }, isDeterministic: true);
        connection.CreateFunction<string, string, string, string, string, string, string?, bool>("exact_address_locality",
            (houseName, houseContext, number, localityName, localityContext, aliases, ownNames) =>
            {
                string[] localities = ProvenOwnAliases(localityName, localityContext, aliases, ownNames);
                if (!CompatibleParents(ParentContext(houseContext), localityContext) || !localities.Any(alias => SameTokens(Normalize(alias),
                    Normalize(PrimaryLocality(houseContext)).OrderBy(value => value, StringComparer.Ordinal).ToArray())))
                {
                    return false;
                }
                return MatchesAddress([houseName], localities.Concat(PrimaryContexts(houseContext)).ToArray(), number, sortedQuery);
            }, isDeterministic: true);
    }

    private static string PrimaryLocality(string context) => context.Split(',', 2, StringSplitOptions.TrimEntries)[0];

    private static string ParentContext(string context) =>
        context.Split(',', 2, StringSplitOptions.TrimEntries) is [_, string parent] ? parent : "";

    private static bool CompatibleParents(string first, string second)
    {
        string[][] firstParts = ParentComponents(first);
        string[][] secondParts = ParentComponents(second);
        if (firstParts.Length == 0 || secondParts.Length == 0)
        {
            return true;
        }
        if (firstParts.Length > secondParts.Length)
        {
            (firstParts, secondParts) = (secondParts, firstParts);
        }
        // The generator records suburb then district. An omitted level is not a
        // conflict; do not mix words from distinct administrative components.
        for (int start = 0; start <= secondParts.Length - firstParts.Length; start++)
        {
            if (firstParts.Select((part, index) => part.SequenceEqual(secondParts[start + index], StringComparer.Ordinal)).All(match => match))
            {
                return true;
            }
        }
        return false;
    }

    private static string[][] ParentComponents(string context) =>
        context.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(part => Normalize(part).OrderBy(value => value, StringComparer.Ordinal).ToArray()).ToArray();

    private static string[] PrimaryContexts(string context) => context.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Prepend(context).Append("").Distinct(StringComparer.Ordinal).ToArray();

    private static string[] ProvenOwnAliases(string name, string context, string aliases, string? ownNames)
    {
        string[][] contextTokens = PrimaryContexts(context).Select(Normalize).ToArray();
        return ReadStreetInterpretation(name, context, aliases, ownNames).Names
            .Where(alias => alias == name || !contextTokens.Any(tokens => SameTokens(Normalize(alias),
                tokens.OrderBy(value => value, StringComparer.Ordinal).ToArray())))
            .ToArray();
    }

    private static bool MatchesAddress(string[] names, string[] contexts, string number, string[] sortedQuery)
    {
        if (Normalize(number) is not [string token])
        {
            return false;
        }
        foreach (string name in names)
        {
            string[] nameTerms = Normalize(name);
            if (nameTerms.Length == 0)
            {
                continue;
            }
            string[]? remainder = RemoveTokens(sortedQuery, nameTerms.Append(token));
            if (remainder is not null && contexts.Any(context => SameTokens(Normalize(context), remainder)))
            {
                return true;
            }
        }
        return false;
    }

    private static void AddExactHouseCandidates(SqliteConnection connection, string[] terms, string[] numberTerms,
        bool exact, List<Candidate> candidates, CancellationToken cancellationToken, bool completeAddress = false)
    {
        // Complete-address proof is applied before LIMIT. The later broad lanes
        // use the same typed-number seed but never receive the ExactAddress tier.
        // Every ordinary query term still constrains all of these indexed probes.
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = CandidateSql(terms.Length, AllTermsRequired, exact, includeHouses: true,
            candidates.Count, numberTerms.Length, completeAddress: completeAddress);
        BindCandidateFilters(command, terms, exact, candidates);
        for (int index = 0; index < numberTerms.Length; index++)
        {
            command.Parameters.AddWithValue(VariantParameter(index), HouseNumberTokenPrefix + numberTerms[index]);
        }

        ReadCandidates(command, completeAddress ? MatchTier.ExactAddress : exact ? MatchTier.ExactTokens : MatchTier.Prefix, candidates, cancellationToken);
    }

    private static void AddTypoCandidates(SqliteConnection connection, string[] terms, int seed, bool includeHouses,
        List<Candidate> candidates, CancellationToken cancellationToken)
    {
        // Correct one word only. Prefer the rarest prefix already identified by
        // the indexed cardinality probes, then the longest eligible word.
        int correction = TypoAlphabet(terms[seed]) is not null ? seed : Enumerable.Range(0, terms.Length)
            .Where(index => TypoAlphabet(terms[index]) is not null)
            .OrderByDescending(index => terms[index].Length)
            .ThenBy(index => terms[index], StringComparer.Ordinal).FirstOrDefault(-1);
        if (correction < 0)
        {
            return;
        }

        int remainingRows = PlaceSearchLimits.CandidateCount;
        foreach (string[] batch in TypoVariants(terms[correction], TypoAlphabet(terms[correction])!)
            .OrderBy(variant => variant, StringComparer.Ordinal).Take(MaximumTypoVariants).Chunk(VariantBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = CandidateSql(terms.Length, correction, exact: false, includeHouses,
                candidates.Count, batch.Length);
            BindCandidateFilters(command, terms, exact: false, candidates);
            command.Parameters["$limit"].Value = remainingRows;
            for (int index = 0; index < batch.Length; index++)
            {
                command.Parameters.AddWithValue(VariantParameter(index), batch[index]);
            }

            remainingRows -= ReadCandidates(command, MatchTier.Prefix, candidates, cancellationToken);
            if (remainingRows == 0)
            {
                break;
            }
        }
    }

    private static void BindCandidateFilters(SqliteCommand command, string[] terms, bool exact, List<Candidate> candidates)
    {
        command.Parameters.AddWithValue("$limit", PlaceSearchLimits.CandidateCount - candidates.Count);
        for (int index = 0; index < candidates.Count; index++)
        {
            command.Parameters.AddWithValue(PriorParameter(index), candidates[index].Id);
        }

        for (int index = 0; index < terms.Length; index++)
        {
            command.Parameters.AddWithValue(string.Create(CultureInfo.InvariantCulture, $"$term{index}"), terms[index]);
            if (!exact)
            {
                command.Parameters.AddWithValue(string.Create(CultureInfo.InvariantCulture, $"$end{index}"),
                    terms[index] + '\uffff');
            }
        }
    }

    private static int ReadCandidates(SqliteCommand command, MatchTier match, List<Candidate> candidates,
        CancellationToken cancellationToken)
    {
        HashSet<long> ids = candidates.Select(candidate => candidate.Id).ToHashSet();
        int rows = 0;
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows++;
            long id = reader.GetInt64(0);
            if (ids.Add(id) && Enum.TryParse(reader.GetString(2), out PlaceKind kind) && Enum.IsDefined(typeof(PlaceKind), kind))
            {
                candidates.Add(new(id, reader.GetString(1), kind, reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.GetString(6), match));
            }
        }

        return rows;
    }

    private static string? TypoAlphabet(string term)
    {
        if (term.Length is < MinimumTypoTokenLength or > MaximumTypoTokenLength)
        {
            return null;
        }

        if (term.All(letter => CyrillicAlphabet.Contains(letter)))
        {
            return CyrillicAlphabet;
        }

        return term.All(letter => LatinAlphabet.Contains(letter)) ? LatinAlphabet : null;
    }

    private static HashSet<string> TypoVariants(string term, string alphabet)
    {
        HashSet<string> variants = new(StringComparer.Ordinal);
        for (int index = 0; index < term.Length; index++)
        {
            string deleted = term.Remove(index, 1);
            variants.Add(deleted);
            foreach (char letter in alphabet)
            {
                variants.Add(deleted.Insert(index, letter.ToString()));
                variants.Add(term.Insert(index, letter.ToString()));
            }

            if (index + 1 < term.Length)
            {
                variants.Add(term.Remove(index + 1, 1).Insert(index, term[index + 1].ToString()));
            }
        }

        foreach (char letter in alphabet)
        {
            variants.Add(term + letter);
        }

        variants.Remove(term);
        return variants;
    }

    private static List<PlaceSearchResult> ReadResults(SqliteConnection connection,
        List<Candidate> candidates, string[] terms, CancellationToken cancellationToken)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT wkb, minx, miny, maxx, maxy, longitude, latitude, anchor
            FROM search_places WHERE id = $id AND typeof(wkb) = 'blob' AND length(wkb) BETWEEN 1 AND $maxBytes
              AND minx BETWEEN -180 AND longitude AND maxx BETWEEN longitude AND 180
              AND miny BETWEEN -90 AND latitude AND maxy BETWEEN latitude AND 90;
            """;
        command.Parameters.AddWithValue("$maxBytes", MaximumGeometryBytes);
        SqliteParameter id = command.Parameters.Add("$id", SqliteType.Integer);
        List<PlaceSearchResult> results = [];
        bool protectedInterpretation = candidates.Any(place => place.ExactStreet || place.Match == MatchTier.ExactAddress);
        foreach (Candidate place in candidates.OrderByDescending(place => place.Match == MatchTier.ExactAddress)
            .ThenByDescending(place => !protectedInterpretation && HasExactHouseNumber(place, terms))
            .ThenByDescending(place => place.ExactStreet)
            .ThenByDescending(place => place.Match)
            .ThenBy(place => place.Kind)
            .ThenBy(place => place.Name, StringComparer.Ordinal)
            .ThenBy(place => place.Context, StringComparer.Ordinal)
            .ThenBy(place => place.SourceId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            id.Value = place.Id;
            using SqliteDataReader reader = command.ExecuteReader();
            if (!reader.Read())
            {
                continue;
            }

            double longitude = reader.GetDouble(5);
            double latitude = reader.GetDouble(6);
            if (!double.IsFinite(longitude) || longitude is < -180 or > 180
                || !double.IsFinite(latitude) || latitude is < -90 or > 90)
            {
                continue;
            }

            results.Add(new(place.SourceId, place.Kind, place.Name, place.Context, place.HouseNumber,
                (byte[])reader.GetValue(0), new(reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3),
                    reader.GetDouble(4)), new(latitude, longitude), reader.GetString(7)));
            if (results.Count == PlaceSearchLimits.ResultCount)
            {
                break;
            }
        }

        return results;
    }

    private static bool HasExactHouseNumber(Candidate place, string[] terms) =>
        place.Kind == PlaceKind.House && Normalize(place.HouseNumber) is [string number]
        && terms.Contains(number, StringComparer.Ordinal);

    private static string[]? RemoveTokens(IEnumerable<string> source, IEnumerable<string> consumed)
    {
        List<string> remainder = source.ToList();
        foreach (string token in consumed)
        {
            if (!remainder.Remove(token))
            {
                return null;
            }
        }
        return remainder.ToArray();
    }

    private static string[] Normalize(string query)
    {
        StringBuilder lowercase = new(query.Length);
        foreach (Rune rune in query.Normalize().EnumerateRunes())
        {
            Rune lower = Rune.ToLowerInvariant(rune);
            lowercase.Append(lower.Value == 'ё' ? "е" : lower.ToString());
        }

        string normalized = Corpus.Replace(lowercase.ToString(), "${suffix}к");
        return Token.Matches(normalized).Select(match => match.Value)
            .Where(token => token is not ("ул" or "улица" or "вул" or "вуліца" or "ul" or "vul"))
            .ToArray();
    }

    private sealed record Candidate(long Id, string SourceId, PlaceKind Kind, string Name, string Context,
        string HouseNumber, string Names, MatchTier Match, bool ExactStreet = false);

    private sealed record StreetInterpretation(string[] Names, string[] Contexts, HashSet<string> OwnNames);

    private enum MatchTier
    {
        Prefix,
        ExactTokens,
        OwnName,
        ExactAddress
    }
}
