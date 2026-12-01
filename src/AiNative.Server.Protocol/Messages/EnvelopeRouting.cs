using Google.Protobuf;

namespace AiNative.Server.Protocol.Wire;

public sealed partial class ServerEnvelope
{
    public Room? RoomField => BodyCase switch
    {
        BodyOneofCase.AllocationResult => AllocationResult.Route,
        BodyOneofCase.AuthenticateResult => AuthenticateResult.Route,
        BodyOneofCase.ResolveMembershipResult => ResolveMembershipResult.Route,
        BodyOneofCase.ReserveMembershipResult => ReserveMembershipResult.Route,
        BodyOneofCase.AbandonSeat => AbandonSeat.Route,
        BodyOneofCase.SeatAbandoned => SeatAbandoned.Route,
        BodyOneofCase.MembershipLeft => MembershipLeft.Route,
        BodyOneofCase.MembershipLeftAck => MembershipLeftAck.Route,
        BodyOneofCase.AdmitPlayer => AdmitPlayer.Route,
        BodyOneofCase.QueryMembership => QueryMembership.Route,
        BodyOneofCase.MembershipResult => MembershipResult.Route,
        BodyOneofCase.PrepareBinding => PrepareBinding.Route,
        BodyOneofCase.BindPlayer => BindPlayer.Route,
        BodyOneofCase.PrepareBindingResult => PrepareBindingResult.Route,
        BodyOneofCase.BindingResult => BindingResult.Route,
        BodyOneofCase.RelayCommand => RelayCommand.Route,
        BodyOneofCase.RoomRequest => RoomRequest.Route,
        BodyOneofCase.RoomEnvelope => RoomEnvelope.Route,
        BodyOneofCase.GatewayRouteLost => GatewayRouteLost.Route,
        BodyOneofCase.RoomClosed => RoomClosed.Route,
        _ => null
    };

    public Connection? ConnectionField => BodyCase switch
    {
        BodyOneofCase.ClaimSession => ClaimSession.Connection,
        BodyOneofCase.SessionReplaced => SessionReplaced.Connection,
        BodyOneofCase.Authenticate => Authenticate.Connection,
        BodyOneofCase.AuthenticateResult => AuthenticateResult.Connection,
        BodyOneofCase.ReserveMembership => ReserveMembership.Connection,
        BodyOneofCase.AbandonMembership => AbandonMembership.Connection,
        BodyOneofCase.AbandonSeat => AbandonSeat.Connection,
        BodyOneofCase.SeatAbandoned => SeatAbandoned.Connection,
        BodyOneofCase.PrepareBinding => PrepareBinding.Connection,
        BodyOneofCase.BindPlayer => BindPlayer.Connection,
        BodyOneofCase.PrepareBindingResult => PrepareBindingResult.Connection,
        BodyOneofCase.BindingResult => BindingResult.Connection,
        BodyOneofCase.RelayCommand => RelayCommand.Connection,
        BodyOneofCase.RoomRequest => RoomRequest.Connection,
        BodyOneofCase.RoomEnvelope => RoomEnvelope.Connection,
        BodyOneofCase.GatewayRouteLost => GatewayRouteLost.Connection,
        _ => null
    };

    public ByteString? PlayerField => BodyCase switch
    {
        BodyOneofCase.ClaimSession => ClaimSession.PlayerId,
        BodyOneofCase.SessionReplaced => SessionReplaced.PlayerId,
        BodyOneofCase.AuthenticateResult => AuthenticateResult.PlayerId,
        BodyOneofCase.ResolveMembership => ResolveMembership.PlayerId,
        BodyOneofCase.ResolveMembershipResult => ResolveMembershipResult.PlayerId,
        BodyOneofCase.ExpireIdleIdentity => ExpireIdleIdentity.PlayerId,
        BodyOneofCase.ExpireIdleIdentityResult => ExpireIdleIdentityResult.PlayerId,
        BodyOneofCase.ReserveMembership => ReserveMembership.PlayerId,
        BodyOneofCase.ReserveMembershipResult => ReserveMembershipResult.PlayerId,
        BodyOneofCase.AbandonMembership => AbandonMembership.PlayerId,
        BodyOneofCase.AbandonSeat => AbandonSeat.PlayerId,
        BodyOneofCase.SeatAbandoned => SeatAbandoned.PlayerId,
        BodyOneofCase.MembershipLeft => MembershipLeft.PlayerId,
        BodyOneofCase.MembershipLeftAck => MembershipLeftAck.PlayerId,
        BodyOneofCase.AdmitPlayer => AdmitPlayer.PlayerId,
        BodyOneofCase.QueryMembership => QueryMembership.PlayerId,
        BodyOneofCase.MembershipResult => MembershipResult.PlayerId,
        BodyOneofCase.PrepareBinding => PrepareBinding.PlayerId,
        BodyOneofCase.BindPlayer => BindPlayer.PlayerId,
        BodyOneofCase.PrepareBindingResult => PrepareBindingResult.PlayerId,
        BodyOneofCase.BindingResult => BindingResult.PlayerId,
        BodyOneofCase.RelayCommand => RelayCommand.PlayerId,
        BodyOneofCase.RoomRequest => RoomRequest.PlayerId,
        _ => null
    };

    public string? ResultCode => BodyCase switch
    {
        BodyOneofCase.RegisterWorkerResult => RegisterWorkerResult.Code,
        BodyOneofCase.WorkerResumeResult => WorkerResumeResult.Code,
        BodyOneofCase.ReconcileWorkerResult => ReconcileWorkerResult.Code,
        BodyOneofCase.AllocationResult => AllocationResult.Code,
        BodyOneofCase.AuthenticateResult => AuthenticateResult.Code,
        BodyOneofCase.ResolveMembershipResult => ResolveMembershipResult.Code,
        BodyOneofCase.ExpireIdleIdentityResult => ExpireIdleIdentityResult.Code,
        BodyOneofCase.ReserveMembershipResult => ReserveMembershipResult.Code,
        BodyOneofCase.SeatAbandoned => SeatAbandoned.Code,
        BodyOneofCase.MembershipResult => MembershipResult.Code,
        BodyOneofCase.PrepareBindingResult => PrepareBindingResult.Code,
        BodyOneofCase.BindingResult => BindingResult.Code,
        _ => null
    };
}
