namespace SmartCore.Identity;

public sealed record InvitationContactCommitmentRequest(string Method,string Contact);
public sealed record InvitationContactCommitmentResponse(int Version,string Method,string ContactCommitment);
public sealed record InvitationContactProofRequest(Guid InvitationId,Guid BusinessId,string Purpose,string Audience);
public sealed record VerifyInvitationContactProofRequest(string Proof,Guid InvitationId,Guid BusinessId,string Purpose,string Audience);
public sealed record InvitationPersonSummaryRequest(Guid PersonId);
public sealed record InvitationPersonSummaryResponse(int Version,Guid PersonId,string DisplayName,string? VerifiedMobile);
public sealed record VerifiedInvitationContactProof(int Version,Guid ProofId,Guid PersonId,Guid SessionId,Guid InvitationId,
    Guid BusinessId,string Purpose,string Audience,string Method,string ContactCommitment,DateTimeOffset ExpiresAt);

public sealed class InvitationContactProofs(Secrets secrets,AccessTokens tokens,AuthenticationService authentication)
{
    public static byte[] DecodeServiceKey(string value)
    {
        if(!System.Text.RegularExpressions.Regex.IsMatch(value,@"\A[A-Za-z0-9_-]{43}\z"))
            throw new InvalidOperationException("Invitation proof service key must be canonical base64url.");
        var decoded=Convert.FromBase64String(value.Replace('-','+').Replace('_','/')+"=");
        var canonical=Convert.ToBase64String(decoded).TrimEnd('=').Replace('+','-').Replace('/','_');
        if(decoded.Length!=32 || canonical!=value)
            throw new InvalidOperationException("Invitation proof service key must encode exactly 32 bytes.");
        return decoded;
    }

    public InvitationContactCommitmentResponse Commitment(InvitationContactCommitmentRequest request)
    {
        if(request is null || request.Method is not ("VerifiedMobile" or "VerifiedEmail"))
            throw new ApiError(400,"INVALID_INVITATION");
        var contact=Input.Contact(request.Method=="VerifiedEmail"?request.Contact:null,
            request.Method=="VerifiedMobile"?request.Contact:null);
        if(contact.Kind!=(request.Method=="VerifiedEmail"?"email":"mobile"))
            throw new ApiError(400,"INVALID_INVITATION");
        return new(1,request.Method,Encode(secrets.Mac("business-invitation-contact-v1",request.Method,contact.Contact)));
    }

    public async Task<IssuedInvitationContactProof> Issue(string accessToken,InvitationContactProofRequest request)
    {
        var binding=Binding(request.InvitationId,request.BusinessId,request.Purpose,request.Audience);
        var session=tokens.Read(accessToken,"development-bff");
        var person=await authentication.Self(session);
        var contact=Input.Contact(person.Email,person.Mobile);
        var method=contact.Kind=="email"?"VerifiedEmail":"VerifiedMobile";
        var commitment=secrets.Mac("business-invitation-contact-v1",method,contact.Contact);
        return tokens.IssueInvitationProof(session,binding,method,commitment);
    }

    public async Task<VerifiedInvitationContactProof> Verify(string accessToken,VerifyInvitationContactProofRequest request)
    {
        var session=tokens.Read(accessToken,"development-bff");
        var person=await authentication.Self(session);
        var claims=tokens.ReadInvitationProof(request.Proof);
        var binding=Binding(request.InvitationId,request.BusinessId,request.Purpose,request.Audience);
        var contact=Input.Contact(person.Email,person.Mobile);
        var method=contact.Kind=="email"?"VerifiedEmail":"VerifiedMobile";
        var currentCommitment=secrets.Mac("business-invitation-contact-v1",method,contact.Contact);
        if(claims.PersonId!=session.PersonId || claims.SessionId!=session.SessionId || claims.Epoch!=session.Epoch
            || claims.InvitationId!=binding.InvitationId || claims.BusinessId!=binding.BusinessId
            || claims.Purpose!=binding.Purpose || claims.Audience!=binding.Audience
            || claims.ContactMethod!=method || !Secrets.Equal(claims.ContactCommitment,currentCommitment))
            throw new ApiError(401,"INVITATION_PROOF_REJECTED");
        return new(1,claims.ProofId,claims.PersonId,claims.SessionId,claims.InvitationId,claims.BusinessId,
            claims.Purpose,claims.Audience,claims.ContactMethod,Encode(claims.ContactCommitment),claims.ExpiresAt);
    }

    public async Task<InvitationPersonSummaryResponse> Summary(Guid personId)
    {
        var person=await authentication.InvitationPersonSummary(personId);
        return new(1,person.PersonId,person.DisplayName,person.Mobile);
    }

    private static InvitationProofBinding Binding(Guid invitationId,Guid businessId,string purpose,string audience)
    {
        if(invitationId==Guid.Empty || businessId==Guid.Empty || purpose is not ("CUSTOMER" or "STAFF")
            || audience!=AccessTokens.InvitationAudience)
            throw new ApiError(401,"INVITATION_PROOF_REJECTED");
        return new(invitationId,businessId,purpose,audience);
    }

    private static string Encode(byte[] value)
        =>Convert.ToBase64String(value).TrimEnd('=').Replace('+','-').Replace('/','_');
}
