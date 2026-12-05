using System.Text.Json;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Candidate;

public static class CandidateCheckpointReader
{
    private static readonly string[] RequiredRoot =
    ["schemaVersion", "instanceName", "lastAcceptedTransitionIndex", "acceptedStateFingerprint", "endpointOccupationSeconds", "sourceIdentity", "runningTimeSupplementRatio"];

    private static readonly string[] RequiredSnapshot =
    ["objectiveValue", "arrivalSecondsByStopId", "departureSecondsByStopId", "stopByStopId", "sectionPrecedenceByKey", "stationEventPrecedenceByKey", "admittedTrainIndices", "runningTimeSupplementSecondsByKey", "verifiedMicroAssignments"];

    private static readonly HashSet<string> AllowedSnapshot = new(
    [.. RequiredSnapshot, "businessObjective", "solutionRole", "boundReport", "trackOrders", "endpointOccupationSeconds"], StringComparer.Ordinal);

    private static readonly string[] RequiredWitness =
    ["stationName", "requirementId", "trainIndex", "isStop", "trackName", "incomingRouteId", "outgoingRouteId", "candidateSnapshotFingerprint", "arrivalSeconds", "departureSeconds", "verificationScope"];

    public static CandidateCheckpointDocument Read(string path, string snapshotProperty)
    {
        string canonicalPath = Path.GetFullPath(path);
        List<CandidateEvidenceFinding> findings = [];
        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(File.ReadAllBytes(canonicalPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "CHECKPOINT_PARSE_ERROR", canonicalPath, exception.Message));
            return new CandidateCheckpointDocument(canonicalPath, null, null, null, null, null, null, null, null, findings, []);
        }

        using JsonDocument json = parsed;

        DetectDuplicateProperties(json.RootElement, "$", findings);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "ROOT_NOT_OBJECT", "$", "Checkpoint root must be an object."));
            return new CandidateCheckpointDocument(canonicalPath, null, null, null, null, null, null, null, null, findings, []);
        }

        foreach (string property in RequiredRoot.Where(required => !json.RootElement.TryGetProperty(required, out _)))
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "MISSING_ROOT_FIELD", "$", $"Missing root field '{property}'."));
        }
        List<string> ignoredRoot = json.RootElement.EnumerateObject()
            .Select(property => property.Name)
            .Where(name => !RequiredRoot.Contains(name, StringComparer.Ordinal) && name != snapshotProperty)
            .ToList();

        int? schema = ReadOptionalInt(json.RootElement, "schemaVersion", "$", findings);
        string? instance = ReadOptionalString(json.RootElement, "instanceName", "$", findings);
        int? transition = ReadOptionalInt(json.RootElement, "lastAcceptedTransitionIndex", "$", findings);
        string? declaredFingerprint = ReadOptionalString(json.RootElement, "acceptedStateFingerprint", "$", findings);
        int? endpoint = ReadOptionalInt(json.RootElement, "endpointOccupationSeconds", "$", findings);
        string? source = ReadOptionalString(json.RootElement, "sourceIdentity", "$", findings);
        double? ratio = ReadOptionalDouble(json.RootElement, "runningTimeSupplementRatio", "$", findings);

        if (!json.RootElement.TryGetProperty(snapshotProperty, out JsonElement snapshot) || snapshot.ValueKind != JsonValueKind.Object)
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "SNAPSHOT_MISSING", "$", $"Snapshot '{snapshotProperty}' is missing or is not an object."));
            return new CandidateCheckpointDocument(canonicalPath, schema, instance, transition, declaredFingerprint, endpoint, source, ratio, null, findings, ignoredRoot);
        }

        foreach (string required in RequiredSnapshot.Where(required => !snapshot.TryGetProperty(required, out _)))
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "MISSING_SNAPSHOT_FIELD", $"$.{snapshotProperty}", $"Missing snapshot field '{required}'."));
        }
        foreach (JsonProperty property in snapshot.EnumerateObject().Where(property => !AllowedSnapshot.Contains(property.Name)))
        {
            findings.Add(new CandidateEvidenceFinding("UNSUPPORTED", "UNSUPPORTED_SNAPSHOT_FIELD", $"$.{snapshotProperty}.{property.Name}",
                $"Snapshot field '{property.Name}' is not supported by the read-only schema."));
        }

        ReadOnlyCandidate? candidate = ParseCandidate(snapshot, $"$.{snapshotProperty}", findings);
        if (candidate?.EndpointOccupationSeconds is int nestedEndpoint && nestedEndpoint != endpoint)
            findings.Add(new CandidateEvidenceFinding("ERROR", "ENDPOINT_OCCUPATION_MISMATCH", $"$.{snapshotProperty}.endpointOccupationSeconds",
                "Snapshot and checkpoint record different endpoint occupation durations."));
        return new CandidateCheckpointDocument(canonicalPath, schema, instance, transition, declaredFingerprint, endpoint, source, ratio, candidate, findings, ignoredRoot);
    }

    /// <summary>Read a versioned standalone joint solution from its original JSON bytes.</summary>
    /// <param name="snapshotBytes">Bytes of the archived standalone candidate.</param>
    /// <param name="instanceName">Expected original dataset identity.</param>
    /// <returns>The parsed timetable and its original selected witnesses.</returns>
    /// <exception cref="InvalidDataException">The snapshot schema, values or instance identity are invalid.</exception>
    public static ReadOnlyCandidate ReadSavedJoint(ReadOnlyMemory<byte> snapshotBytes, string instanceName)
    {
        if (snapshotBytes.Span.StartsWith(System.Text.Encoding.UTF8.Preamble)) snapshotBytes = snapshotBytes[3..];
        using JsonDocument document = JsonDocument.Parse(snapshotBytes);
        JsonElement root = document.RootElement;
        List<CandidateEvidenceFinding> findings = [];
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a standalone snapshot object.");
        DetectDuplicateProperties(root, "$", findings);
        int? formatVersion = ReadOptionalInt(root, "formatVersion", "$", findings);
        if (formatVersion is not (>= 1 and <= 7) ||
            !string.Equals(ReadOptionalString(root, "instanceName", "$", findings), instanceName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Standalone snapshot format or dataset identity differs.");
        foreach (string required in RequiredSnapshot)
            if (!root.TryGetProperty(required, out _)) throw new InvalidDataException($"Missing snapshot field: {required}.");
        foreach (JsonProperty property in root.EnumerateObject())
            if (!AllowedSnapshot.Contains(property.Name) && property.Name is not ("formatVersion" or "instanceName" or "serviceObjective"))
                throw new InvalidDataException($"Unsupported standalone snapshot field: {property.Name}.");
        ReadOnlyCandidate? candidate = ParseCandidate(root, "$", findings);
        if (candidate is null || findings.Count != 0)
            throw new InvalidDataException($"Invalid standalone snapshot: {string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message))}");
        if (formatVersion >= 7 && candidate.EndpointOccupationSeconds is null)
            throw new InvalidDataException("Version 7 snapshots require endpoint occupation metadata.");
        if (candidate.SectionPrecedenceByKey.Values.Concat(candidate.StationEventPrecedenceByKey.Values).Any(value => value is not (0 or 1)))
            throw new InvalidDataException("A saved precedence value is not binary.");
        return candidate;
    }

    private static ReadOnlyCandidate? ParseCandidate(JsonElement snapshot, string location, List<CandidateEvidenceFinding> findings)
    {
        double? objective = ReadOptionalDouble(snapshot, "objectiveValue", location, findings);
        Dictionary<string, double>? arrivals = ReadDoubleDictionary(snapshot, "arrivalSecondsByStopId", location, findings);
        Dictionary<string, double>? departures = ReadDoubleDictionary(snapshot, "departureSecondsByStopId", location, findings);
        Dictionary<string, int>? stops = ReadIntDictionary(snapshot, "stopByStopId", location, findings, binary: true);
        Dictionary<string, int>? section = ReadIntDictionary(snapshot, "sectionPrecedenceByKey", location, findings, binary: false);
        Dictionary<string, int>? station = ReadIntDictionary(snapshot, "stationEventPrecedenceByKey", location, findings, binary: false);
        Dictionary<string, double>? supplements = ReadDoubleDictionary(snapshot, "runningTimeSupplementSecondsByKey", location, findings);
        int[]? trains = ReadIntArray(snapshot, "admittedTrainIndices", location, findings);
        List<ReadOnlyWitness>? witnesses = ReadWitnesses(snapshot, location, findings);
        int? endpoint = ReadOptionalInt(snapshot, "endpointOccupationSeconds", location, findings);
        if (endpoint is < 0 or > 86400)
            findings.Add(new("ERROR", "ENDPOINT_OCCUPATION_INVALID", location, "Endpoint occupation must be in [0, 86400] seconds."));
        if (objective is null || arrivals is null || departures is null || stops is null || section is null || station is null || supplements is null || trains is null || witnesses is null)
        {
            return null;
        }
        return new ReadOnlyCandidate(objective.Value, arrivals, departures, stops, section, station, trains, supplements, witnesses,
            ReadTrackOrders(snapshot, location, findings), endpoint);
    }

    /// <summary>Read explicit physical track orders while preserving legacy snapshots with no order evidence.</summary>
    /// <param name="snapshot">Embedded or standalone snapshot object.</param>
    /// <param name="location">JSON path of the snapshot.</param>
    /// <param name="findings">Receives malformed order fields without fabricating a direction.</param>
    /// <returns>The directed visit pairs recorded by the producer.</returns>
    private static List<ReadOnlyTrackOrder> ReadTrackOrders(JsonElement snapshot, string location,
        ICollection<CandidateEvidenceFinding> findings)
    {
        List<ReadOnlyTrackOrder> result = [];
        if (!snapshot.TryGetProperty("trackOrders", out JsonElement array) || array.ValueKind == JsonValueKind.Null)
            return result;
        string path = $"{location}.trackOrders";
        if (array.ValueKind != JsonValueKind.Array)
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "INVALID_TRACK_ORDER_EVIDENCE", path, "Expected an array of track orders."));
            return result;
        }
        string[] fields = ["stationId", "trackId", "leadingStopId", "followingStopId"];
        int index = 0;
        foreach (JsonElement item in array.EnumerateArray())
        {
            string itemLocation = $"{path}[{index++}]";
            if (item.ValueKind != JsonValueKind.Object ||
                fields.Any(name => !item.TryGetProperty(name, out var value) ||
                    value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())) ||
                item.EnumerateObject().Any(property => !fields.Contains(property.Name, StringComparer.Ordinal)))
            {
                findings.Add(new CandidateEvidenceFinding("ERROR", "INVALID_TRACK_ORDER_EVIDENCE", itemLocation,
                    "Expected stationId, trackId, leadingStopId and followingStopId as nonempty strings."));
                continue;
            }
            result.Add(new ReadOnlyTrackOrder(item.GetProperty("stationId").GetString()!, item.GetProperty("trackId").GetString()!,
                item.GetProperty("leadingStopId").GetString()!, item.GetProperty("followingStopId").GetString()!));
        }
        return result;
    }

    private static List<ReadOnlyWitness>? ReadWitnesses(JsonElement snapshot, string location, List<CandidateEvidenceFinding> findings)
    {
        if (!snapshot.TryGetProperty("verifiedMicroAssignments", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        List<ReadOnlyWitness> result = [];
        int index = 0;
        foreach (JsonElement item in array.EnumerateArray())
        {
            string itemLocation = $"{location}.verifiedMicroAssignments[{index}]";
            if (item.ValueKind != JsonValueKind.Object)
            {
                findings.Add(new CandidateEvidenceFinding("ERROR", "WITNESS_NOT_OBJECT", itemLocation, "Witness must be an object."));
                index++;
                continue;
            }
            foreach (string required in RequiredWitness.Where(required => !item.TryGetProperty(required, out _)))
            {
                findings.Add(new CandidateEvidenceFinding("ERROR", "MISSING_WITNESS_FIELD", itemLocation, $"Missing witness field '{required}'."));
            }
            foreach (JsonProperty property in item.EnumerateObject().Where(property => !RequiredWitness.Contains(property.Name, StringComparer.Ordinal)))
            {
                findings.Add(new CandidateEvidenceFinding("UNSUPPORTED", "UNSUPPORTED_WITNESS_FIELD", $"{itemLocation}.{property.Name}",
                    $"Witness field '{property.Name}' is unsupported."));
            }
            string? stationName = ReadOptionalString(item, "stationName", itemLocation, findings);
            string? requirementId = ReadOptionalString(item, "requirementId", itemLocation, findings);
            int? trainIndex = ReadOptionalInt(item, "trainIndex", itemLocation, findings);
            bool? isStop = ReadOptionalBool(item, "isStop", itemLocation, findings);
            string? track = ReadOptionalString(item, "trackName", itemLocation, findings);
            int? incoming = ReadNullableInt(item, "incomingRouteId", itemLocation, findings, out bool incomingPresent);
            int? outgoing = ReadNullableInt(item, "outgoingRouteId", itemLocation, findings, out bool outgoingPresent);
            string? fingerprint = ReadOptionalString(item, "candidateSnapshotFingerprint", itemLocation, findings);
            double? arrival = ReadOptionalDouble(item, "arrivalSeconds", itemLocation, findings);
            double? departure = ReadOptionalDouble(item, "departureSeconds", itemLocation, findings);
            string? scope = ReadOptionalString(item, "verificationScope", itemLocation, findings);
            if (stationName is not null && requirementId is not null && trainIndex is not null && isStop is not null && track is not null &&
                incomingPresent && outgoingPresent && fingerprint is not null && arrival is not null && departure is not null && scope is not null)
            {
                result.Add(new ReadOnlyWitness(stationName, requirementId, trainIndex.Value, isStop.Value, track, incoming, outgoing,
                    fingerprint, arrival.Value, departure.Value, scope));
            }
            index++;
        }
        return result;
    }

    private static Dictionary<string, double>? ReadDoubleDictionary(JsonElement parent, string name, string location, List<CandidateEvidenceFinding> findings)
    {
        if (!parent.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        Dictionary<string, double> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDouble(out double number) || !double.IsFinite(number))
            {
                findings.Add(new CandidateEvidenceFinding("ERROR", "INVALID_NUMBER", $"{location}.{name}.{property.Name}", "Expected a finite number."));
                continue;
            }
            result[property.Name] = number;
        }
        return result;
    }

    private static Dictionary<string, int>? ReadIntDictionary(JsonElement parent, string name, string location, List<CandidateEvidenceFinding> findings, bool binary)
    {
        if (!parent.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        Dictionary<string, int> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int number))
            {
                findings.Add(new CandidateEvidenceFinding("ERROR", "INVALID_INTEGER", $"{location}.{name}.{property.Name}", "Expected an integer."));
                continue;
            }
            if (binary && number is not 0 and not 1)
            {
                findings.Add(new CandidateEvidenceFinding("ERROR", "NON_BINARY_STOP", $"{location}.{name}.{property.Name}", $"Stop state must be 0 or 1, actual {number}."));
            }
            result[property.Name] = number;
        }
        return result;
    }

    private static int[]? ReadIntArray(JsonElement parent, string name, string location, List<CandidateEvidenceFinding> findings)
    {
        if (!parent.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        List<int> result = [];
        int index = 0;
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (!item.TryGetInt32(out int number))
            {
                findings.Add(new CandidateEvidenceFinding("ERROR", "INVALID_INTEGER", $"{location}.{name}[{index}]", "Expected an integer."));
            }
            else
            {
                result.Add(number);
            }
            index++;
        }
        return result.ToArray();
    }

    private static string? ReadOptionalString(JsonElement parent, string name, string location, List<CandidateEvidenceFinding> findings)
    {
        if (!parent.TryGetProperty(name, out JsonElement value)) return null;
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "INVALID_STRING", $"{location}.{name}", "Expected a nonempty string."));
            return null;
        }
        return value.GetString();
    }

    private static int? ReadOptionalInt(JsonElement parent, string name, string location, List<CandidateEvidenceFinding> findings)
    {
        if (!parent.TryGetProperty(name, out JsonElement value)) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "INVALID_INTEGER", $"{location}.{name}", "Expected an integer."));
            return null;
        }
        return result;
    }

    private static double? ReadOptionalDouble(JsonElement parent, string name, string location, List<CandidateEvidenceFinding> findings)
    {
        if (!parent.TryGetProperty(name, out JsonElement value)) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double result) || !double.IsFinite(result))
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "INVALID_NUMBER", $"{location}.{name}", "Expected a finite number."));
            return null;
        }
        return result;
    }

    private static bool? ReadOptionalBool(JsonElement parent, string name, string location, List<CandidateEvidenceFinding> findings)
    {
        if (!parent.TryGetProperty(name, out JsonElement value)) return null;
        if (value.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "INVALID_BOOLEAN", $"{location}.{name}", "Expected a boolean."));
            return null;
        }
        return value.GetBoolean();
    }

    private static int? ReadNullableInt(JsonElement parent, string name, string location, List<CandidateEvidenceFinding> findings, out bool present)
    {
        present = parent.TryGetProperty(name, out JsonElement value);
        if (!present || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
        {
            findings.Add(new CandidateEvidenceFinding("ERROR", "INVALID_NULLABLE_INTEGER", $"{location}.{name}", "Expected an integer or null."));
            return null;
        }
        return result;
    }

    private static void DetectDuplicateProperties(JsonElement element, string location, List<CandidateEvidenceFinding> findings)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    findings.Add(new CandidateEvidenceFinding("ERROR", "DUPLICATE_JSON_PROPERTY", location,
                        $"Duplicate JSON property '{property.Name}'."));
                }
                DetectDuplicateProperties(property.Value, $"{location}.{property.Name}", findings);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in element.EnumerateArray())
            {
                DetectDuplicateProperties(item, $"{location}[{index}]", findings);
                index++;
            }
        }
    }
}
