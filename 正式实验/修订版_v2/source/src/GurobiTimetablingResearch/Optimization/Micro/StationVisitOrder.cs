using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.Optimization;

/// <summary>Physical ordering evidence for two visits, in the caller's train order.</summary>
internal readonly record struct StationVisitOrder(SelectedRouteEventOrder Track, SelectedRouteEventOrder Incoming,
    SelectedRouteEventOrder Outgoing, bool TrackOverlap, bool Inconsistent)
{
    /// <summary>Resolves occupation and the two independent section directions for fixed visits.</summary>
    /// <param name="sameTrack">Whether the visits chose the same physical track.</param>
    /// <param name="firstStart">Start of the first occupation in seconds.</param>
    /// <param name="firstEnd">End of the first occupation in seconds.</param>
    /// <param name="secondStart">Start of the second occupation in seconds.</param>
    /// <param name="secondEnd">End of the second occupation in seconds.</param>
    /// <param name="incoming">Order on the common incoming section, if known.</param>
    /// <param name="outgoing">Order on the common outgoing section, if known.</param>
    /// <param name="witness">Physical order selected for the two visits on this track, if recorded.</param>
    /// <returns>The order for the entire track occupation and the independent section orders.</returns>
    internal static StationVisitOrder Resolve(bool sameTrack, double firstStart, double firstEnd,
        double secondStart, double secondEnd, SelectedRouteEventOrder incoming, SelectedRouteEventOrder outgoing,
        SelectedRouteEventOrder witness = SelectedRouteEventOrder.None)
    {
        const SelectedRouteEventOrder none = SelectedRouteEventOrder.None;
        if (!sameTrack) return new(none, incoming, outgoing, false, false);
        bool forward = firstEnd <= secondStart + TimetableTimePolicy.NumericToleranceSeconds;
        bool reverse = secondEnd <= firstStart + TimetableTimePolicy.NumericToleranceSeconds;
        SelectedRouteEventOrder track = witness != none ? witness : forward != reverse
            ? (forward ? SelectedRouteEventOrder.FirstBeforeSecond : SelectedRouteEventOrder.SecondBeforeFirst)
            : incoming != none ? incoming : outgoing != none ? outgoing : SelectedRouteEventOrder.UnwitnessedTrackTie;
        return new(track, incoming, outgoing, !forward && !reverse,
            (incoming != none && incoming != track) || (outgoing != none && outgoing != track) ||
            (witness == SelectedRouteEventOrder.FirstBeforeSecond && !forward) ||
            (witness == SelectedRouteEventOrder.SecondBeforeFirst && !reverse));
    }

    /// <summary>Chooses the track direction or the matching event side's section direction.</summary>
    /// <param name="firstIncoming">Whether the first event is an arrival.</param>
    /// <param name="secondIncoming">Whether the second event is an arrival.</param>
    /// <returns>The physical order relevant to this selected pair of events.</returns>
    internal SelectedRouteEventOrder For(bool firstIncoming, bool secondIncoming) =>
        Track != SelectedRouteEventOrder.None ? Track : firstIncoming != secondIncoming ? SelectedRouteEventOrder.None :
        firstIncoming ? Incoming : Outgoing;

    /// <summary>Reads the binary order of two trains on the same incident section.</summary>
    /// <param name="orders">Section-order values keyed in the orientation used by the model.</param>
    /// <param name="firstTrain">First train in the caller's pair.</param>
    /// <param name="secondTrain">Second train in the caller's pair.</param>
    /// <param name="firstSection">Section traversed by the first train.</param>
    /// <param name="secondSection">Section traversed by the second train.</param>
    /// <returns>The order in the caller's orientation, or None if no shared bit exists.</returns>
    internal static SelectedRouteEventOrder Section(IReadOnlyDictionary<string, int>? orders, int firstTrain,
        int secondTrain, string? firstSection, string? secondSection)
    {
        if (orders is null || string.IsNullOrEmpty(firstSection) ||
            !string.Equals(firstSection, secondSection, StringComparison.OrdinalIgnoreCase)) return SelectedRouteEventOrder.None;
        if (orders.TryGetValue(BasicMilpModelBuilder.BuildSectionPrecedenceKey(firstSection, firstTrain, secondTrain), out int bit))
            return bit == 0 ? SelectedRouteEventOrder.FirstBeforeSecond : SelectedRouteEventOrder.SecondBeforeFirst;
        if (orders.TryGetValue(BasicMilpModelBuilder.BuildSectionPrecedenceKey(firstSection, secondTrain, firstTrain), out bit))
            return bit == 0 ? SelectedRouteEventOrder.SecondBeforeFirst : SelectedRouteEventOrder.FirstBeforeSecond;
        return SelectedRouteEventOrder.None;
    }
}
