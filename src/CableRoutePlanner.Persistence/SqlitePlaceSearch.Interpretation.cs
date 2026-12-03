using Microsoft.Data.Sqlite;

namespace CableRoutePlanner.Persistence;

public sealed partial class SqlitePlaceSearch
{
    private static void RegisterInterpretationFunctions(SqliteConnection connection, string[] terms, string[] ownNameKeys)
    {
        string[] query = terms.OrderBy(term => term, StringComparer.Ordinal).ToArray();
        HashSet<string> possibleNames = new(ownNameKeys, StringComparer.Ordinal);
        connection.CreateFunction<string, bool>("possible_street_name", possibleNames.Contains, isDeterministic: true);
        connection.CreateFunction<string, string>("own_name", value => OwnNameSignature(Normalize(value)), isDeterministic: true);
        connection.CreateFunction<string, string>("primary_locality", PrimaryLocality, isDeterministic: true);
        connection.CreateFunction<string, string, bool>("same_locality", SameLocality, isDeterministic: true);
        connection.CreateFunction<string, string, string, bool>("compatible_locality_parents", static (parent, first, second) =>
            CompatibleParents(parent, ParentContext(first)) && CompatibleParents(parent, ParentContext(second))
            && CompatibleParents(ParentContext(first), ParentContext(second)), isDeterministic: true);
        connection.CreateFunction<string, string, bool>("address_name_fits", (name, number) =>
            Normalize(number) is [string token] && RemoveTokens(query, Normalize(name).Append(token)) is not null, isDeterministic: true);
        connection.CreateFunction<long, string, string, string, string?, bool>("exact_street",
            (_, name, context, aliases, ownNames) => MatchesInterpretation(ProvenOwnAliases(name, context, aliases, ownNames),
                [PrimaryLocality(context)], ParentContext(context), "", query), isDeterministic: true);
        connection.CreateFunction<string, string, string, string?, string, string, string, string?, bool>("exact_street_locality",
            (name, context, aliases, ownNames, localityName, localityContext, localityAliases, localityOwnNames) =>
                MatchesInterpretation(ProvenOwnAliases(name, context, aliases, ownNames),
                    LocalityForms(localityName, localityContext, localityAliases, localityOwnNames, context),
                    ParentContext(context), "", query), isDeterministic: true);
        connection.CreateFunction<string, string, string, bool>("exact_address_primary", (name, context, number) =>
            MatchesInterpretation([name], [PrimaryLocality(context)], ParentContext(context), number, query), isDeterministic: true);
        connection.CreateFunction<string, string, string, string, string, string, string, string?, bool>("exact_address_alias",
            (name, context, number, aliases, streetName, streetContext, streetAliases, streetOwnNames) =>
                SameLocality(context, streetContext) && MatchesInterpretation(
                    AddressForms(name, aliases, streetName, streetContext, streetAliases, streetOwnNames),
                    [PrimaryLocality(context)], ParentContext(context), number, query),
            isDeterministic: true);
        connection.CreateFunction<string, string, string, string, string, string, string, string?, string, string, string, string?, bool>(
            "exact_address_alias_locality",
            (name, context, number, aliases, streetName, streetContext, streetAliases, streetOwnNames,
                localityName, localityContext, localityAliases, localityOwnNames) =>
                MatchesInterpretation(AddressForms(name, aliases, streetName, streetContext, streetAliases, streetOwnNames),
                    LocalityForms(localityName, localityContext, localityAliases, localityOwnNames, context, streetContext),
                    ParentContext(context), number, query),
            isDeterministic: true);
        connection.CreateFunction<string, string, string, string, string, string, string?, bool>("exact_address_locality",
            (name, context, number, localityName, localityContext, localityAliases, localityOwnNames) =>
                MatchesInterpretation([name], LocalityForms(localityName, localityContext, localityAliases, localityOwnNames, context),
                    ParentContext(context), number, query), isDeterministic: true);
    }

    private static bool SameLocality(string first, string second) =>
        PrimaryLocality(first).Length > 0 && CompatibleParents(ParentContext(first), ParentContext(second))
        && SameTokens(Normalize(PrimaryLocality(first)), Normalize(PrimaryLocality(second)).OrderBy(value => value, StringComparer.Ordinal).ToArray());

    private static string[] AddressForms(string name, string aliases,
        string streetName, string streetContext, string streetAliases, string? streetOwnNames)
    {
        string[] forms = ProvenOwnAliases(streetName, streetContext, streetAliases, streetOwnNames);
        if (!forms.Any(form => SameTokens(Normalize(form), Normalize(name).OrderBy(value => value, StringComparer.Ordinal).ToArray())))
        {
            return [];
        }
        // Both records must carry the actual alias; a set-only own-name key
        // cannot prove the primary name's token multiplicity or a house's alias.
        return ReadAliases(aliases).Prepend(name).Where(alias => forms.Any(form =>
            SameTokens(Normalize(form), Normalize(alias).OrderBy(value => value, StringComparer.Ordinal).ToArray()))).ToArray();
    }

    private static string[] LocalityForms(string name, string context, string aliases, string? ownNames, params string[] addressContexts)
    {
        string[] forms = ProvenOwnAliases(name, context, aliases, ownNames);
        for (int index = 0; index < addressContexts.Length; index++)
        {
            string address = addressContexts[index];
            if (!CompatibleParents(ParentContext(address), context) || !forms.Any(form => SameTokens(Normalize(form),
                Normalize(PrimaryLocality(address)).OrderBy(value => value, StringComparer.Ordinal).ToArray())))
            {
                return [];
            }
            for (int earlier = 0; earlier < index; earlier++)
            {
                if (!CompatibleParents(ParentContext(address), ParentContext(addressContexts[earlier])))
                {
                    return [];
                }
            }
        }
        return forms;
    }

    private static bool MatchesInterpretation(string[] streetForms, string[] localityForms,
        string parents, string number, string[] query)
    {
        // Empty locality forms mean a witness failed, not permission to drop its
        // conflicting parents. Direct records use a one-element (possibly empty) list.
        if (localityForms.Length == 0)
        {
            return false;
        }
        string[] house = number.Length == 0 ? [] : Normalize(number);
        if (number.Length > 0 && house.Length != 1)
        {
            return false;
        }
        foreach (string form in streetForms)
        {
            string[] name = Normalize(form);
            if (name.Length == 0)
            {
                continue;
            }
            string[]? remainder = RemoveTokens(query, name.Concat(house));
            if (remainder is null)
            {
                continue;
            }
            if (remainder.Length == 0)
            {
                return true;
            }
            string[][] components = ParentComponents(parents);
            if (ConsumesParents(remainder, components) || localityForms.Any(locality =>
                RemoveTokens(remainder, Normalize(locality)) is { } rest && ConsumesParents(rest, components)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ConsumesParents(string[] query, string[][] components)
    {
        if (query.Length == 0)
        {
            return true;
        }
        int complete = (1 << query.Length) - 1;
        HashSet<int> masks = [0];
        foreach (string[] component in components)
        {
            foreach (int used in masks.ToArray())
            {
                int mask = used;
                foreach (string token in component)
                {
                    // Equal occurrences are interchangeable, but each must be
                    // consumed once. Find the first unused matching occurrence.
                    int index = -1;
                    for (int position = 0; position < query.Length; position++)
                    {
                        if ((mask & (1 << position)) == 0 && query[position] == token)
                        {
                            index = position;
                            break;
                        }
                    }
                    if (index < 0)
                    {
                        mask = -1;
                        break;
                    }
                    mask |= 1 << index;
                }
                if (mask >= 0)
                {
                    masks.Add(mask);
                }
            }
            if (masks.Contains(complete))
            {
                return true;
            }
        }
        return masks.Contains(complete);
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
}
