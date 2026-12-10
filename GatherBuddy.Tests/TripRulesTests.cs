using GatherBuddy.ForkLogic;
using Xunit;
using Trip = GatherBuddy.ForkLogic.TripRules.Trip;

public class TripRulesTests
{
    [Fact]
    public void Fewer_gil_wins_and_at_the_same_gil_no_teleport_wins()
    {
        Assert.True(TripRules.Cheaper(new Trip(100, true), new Trip(300, true)));
        Assert.True(TripRules.Cheaper(TripRules.Aethernet, new Trip(0, true)));
        Assert.False(TripRules.Cheaper(new Trip(0, true), TripRules.Aethernet));
        Assert.False(TripRules.Cheaper(new Trip(0, true), new Trip(0, true)));
    }

    [Fact]
    public void With_no_shard_in_view_the_character_walks_rather_than_waiting_for_one()
    {
        Assert.True(TripRules.WalkInstead(400, null, 5, 15));
        Assert.False(TripRules.WalkInstead(400, 20, 5, 15));
        Assert.True(TripRules.WalkInstead(30, 20, 5, 15));
    }

    [Fact]
    public void After_a_landing_the_shard_gets_time_to_load_before_the_hop_is_given_up()
    {
        Assert.Equal(TripRules.NoShardStep.Wait, TripRules.WhenNoShard(0, targetInThisZone: false));
        Assert.Equal(TripRules.NoShardStep.Wait, TripRules.WhenNoShard(TripRules.NoShardGraceSeconds - 0.1, targetInThisZone: true));
        Assert.Equal(TripRules.NoShardStep.Walk, TripRules.WhenNoShard(TripRules.NoShardGraceSeconds, targetInThisZone: true));
        Assert.Equal(TripRules.NoShardStep.AskLifestream, TripRules.WhenNoShard(TripRules.NoShardGraceSeconds, targetInThisZone: false));
        Assert.Equal(TripRules.NoShardStep.AskLifestream, TripRules.WhenNoShard(600, targetInThisZone: false));
        Assert.InRange(TripRules.NoShardGraceSeconds, 3, 15);
    }

    [Fact]
    public void A_hop_Lifestream_keeps_refusing_ends_the_trip_as_failed()
    {
        Assert.False(TripRules.GivesUpDirectHop(0));
        Assert.False(TripRules.GivesUpDirectHop(TripRules.DirectHopTries - 1));
        Assert.True(TripRules.GivesUpDirectHop(TripRules.DirectHopTries));
        Assert.InRange(TripRules.DirectHopTries, 5, 60);
    }

    [Fact]
    public void On_foot_near_a_vendor_the_run_walks_instead_of_mounting_for_a_landing_point()
    {
        Assert.True(TripRules.WalksToVendor(true, 24.7f));
        Assert.False(TripRules.WalksToVendor(true, 120f));
        Assert.False(TripRules.WalksToVendor(false, 24.7f));
    }

    [Fact]
    public void The_last_stretch_to_a_vendor_off_the_mesh_is_walked_straight_only_when_short_and_level()
    {
        Assert.True(TripRules.WalksStraight(true, 9.1f, 0.1f));
        Assert.False(TripRules.WalksStraight(true, 14f, 0.1f));
        Assert.False(TripRules.WalksStraight(true, 9.1f, 3f));
        Assert.False(TripRules.WalksStraight(false, 9.1f, 0.1f));
    }

    [Fact]
    public void Standing_on_a_canopy_right_above_the_vendor_is_recognised()
    {
        Assert.True(TripRules.StandsAbove(0.1f, 3.2f, 5f, 2f));
        Assert.False(TripRules.StandsAbove(0.1f, 1.0f, 5f, 2f));
        Assert.False(TripRules.StandsAbove(9f, 3.2f, 5f, 2f));
    }

    [Fact]
    public void Home_is_an_inn_room_or_a_house_interior_and_not_the_ward_outside()
    {
        Assert.True(TripRules.IsHome(TripRules.InnRoom));
        Assert.True(TripRules.IsHome(TripRules.HousingInterior));
        Assert.False(TripRules.IsHome(13));
        Assert.False(TripRules.IsHome(0));
        Assert.False(TripRules.IsHome(1));
    }
}
