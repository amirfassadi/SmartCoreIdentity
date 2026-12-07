using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;

namespace SmartCore.Identity;

public sealed record AccessProof(Guid PersonId,Guid SessionId,long Epoch,string ClientId);
public sealed record SessionTokens(Guid SessionId,string AccessToken,string RefreshToken,DateTimeOffset ExpiresAt,DateTimeOffset AccessExpiresAt);
public sealed record InvitationProofBinding(Guid InvitationId,Guid BusinessId,string Purpose,string Audience);
public sealed record InvitationProofClaims(Guid ProofId,Guid PersonId,Guid SessionId,long Epoch,string ClientId,
    Guid InvitationId,Guid BusinessId,string Purpose,string Audience,string ContactMethod,byte[] ContactCommitment,
    DateTimeOffset IssuedAt,DateTimeOffset ExpiresAt);
public sealed record IssuedInvitationContactProof(int Version,string Proof,string ProofId,DateTimeOffset ExpiresAt);

// Development issuer/validator, deliberately independent of provisioning/material keys.
public sealed class AccessTokens
{
    private readonly SigningCredentials signing;
    private readonly TokenValidationParameters validation;
    private readonly TokenValidationParameters invitationValidation;
    private readonly JwtSecurityTokenHandler handler=new() {MapInboundClaims=false};
    private readonly TimeProvider clock;
    public const string InvitationAudience="smartcore-business-invitation-acceptance-v1";
    public AccessTokens(string key,TimeProvider clock)
    {
        var bytes=Convert.FromBase64String(key);
        if(bytes.Length!=32) throw new InvalidOperationException("A 32-byte access signing key is required.");
        this.clock=clock;
        var securityKey=new SymmetricSecurityKey(bytes);
        signing=new(securityKey,SecurityAlgorithms.HmacSha256);
        validation=new()
        {
            ValidateIssuer=true,ValidIssuer="smartcore-development-identity",
            ValidateAudience=true,ValidAudience="smartcore-development-bff",
            ValidateIssuerSigningKey=true,IssuerSigningKey=securityKey,RequireSignedTokens=true,
            RequireExpirationTime=true,ValidateLifetime=true,ClockSkew=TimeSpan.Zero,
            ValidAlgorithms=new[]{SecurityAlgorithms.HmacSha256},
            LifetimeValidator=(start,end,_,_)=>start is not null && end is not null
                && start.Value<=clock.GetUtcNow().UtcDateTime && end.Value>clock.GetUtcNow().UtcDateTime
        };
        invitationValidation=new()
        {
            ValidateIssuer=true,ValidIssuer="smartcore-development-identity",
            ValidateAudience=true,ValidAudience=InvitationAudience,
            ValidateIssuerSigningKey=true,IssuerSigningKey=securityKey,RequireSignedTokens=true,
            RequireExpirationTime=true,ValidateLifetime=true,ClockSkew=TimeSpan.Zero,
            ValidAlgorithms=new[]{SecurityAlgorithms.HmacSha256},
            LifetimeValidator=(start,end,_,_)=>start is not null && end is not null
                && start.Value<=clock.GetUtcNow().UtcDateTime && end.Value>clock.GetUtcNow().UtcDateTime
        };
    }
    public SessionTokens Issue(Guid person,Guid session,long epoch,string client,string refresh,DateTimeOffset deadline)
    {
        var now=DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds());
        var end=DateTimeOffset.FromUnixTimeSeconds(Math.Min(now.AddSeconds(900).ToUnixTimeSeconds(),deadline.ToUnixTimeSeconds()));
        if(end<=now) throw new ApiError(401,"UNAUTHORIZED");
        var claims=new[]{new Claim("sub",person.ToString()),new Claim("sid",session.ToString()),
            new Claim("epoch",epoch.ToString(CultureInfo.InvariantCulture)),new Claim("client",client)};
        var jwt=new JwtSecurityToken(validation.ValidIssuer,validation.ValidAudience,claims,now.UtcDateTime,end.UtcDateTime,signing);
        return new(session,handler.WriteToken(jwt),refresh,deadline,end);
    }
    public AccessProof Read(string token,string client)
    {
        try
        {
            if(token.Length>4096) throw new ApiError(401,"UNAUTHORIZED");
            var claims=handler.ValidateToken(token,validation,out _);
            if(!Guid.TryParse(claims.FindFirstValue("sub"),out var person) || !Guid.TryParse(claims.FindFirstValue("sid"),out var session)
                || !long.TryParse(claims.FindFirstValue("epoch"),NumberStyles.None,CultureInfo.InvariantCulture,out var epoch)
                || epoch<0 || claims.FindFirstValue("client")!=client) throw new ApiError(401,"UNAUTHORIZED");
            return new(person,session,epoch,client);
        }
        catch(Exception e) when(e is SecurityTokenException or ArgumentException or FormatException)
        {throw new ApiError(401,"UNAUTHORIZED");}
    }

    public IssuedInvitationContactProof IssueInvitationProof(AccessProof session,InvitationProofBinding binding,
        string contactMethod,byte[] contactCommitment)
    {
        ValidateInvitationBinding(binding);
        if(contactMethod is not ("VerifiedMobile" or "VerifiedEmail") || contactCommitment.Length!=32)
            throw new ApiError(401,"INVITATION_PROOF_REJECTED");
        var now=DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds());
        var expiresAt=now.AddSeconds(60);
        var proofId=Guid.NewGuid();
        var claims=new[]
        {
            new Claim("proof_type","business-invitation-contact-v1"),
            new Claim("sub",session.PersonId.ToString("D")),
            new Claim("sid",session.SessionId.ToString("D")),
            new Claim("epoch",session.Epoch.ToString(CultureInfo.InvariantCulture)),
            new Claim("client",session.ClientId),
            new Claim("jti",proofId.ToString("D")),
            new Claim("invitation_id",binding.InvitationId.ToString("D")),
            new Claim("business_id",binding.BusinessId.ToString("D")),
            new Claim("purpose",binding.Purpose),
            new Claim("contact_method",contactMethod),
            new Claim("contact_commitment",Base64Url(contactCommitment)),
        };
        var token=new JwtSecurityToken("smartcore-development-identity",InvitationAudience,claims,
            now.UtcDateTime,expiresAt.UtcDateTime,signing);
        return new(1,handler.WriteToken(token),proofId.ToString("D"),expiresAt);
    }

    public InvitationProofClaims ReadInvitationProof(string token)
    {
        try
        {
            if(token is null || token.Length>4096) throw new ApiError(401,"INVITATION_PROOF_REJECTED");
            var principal=handler.ValidateToken(token,invitationValidation,out var validated);
            var jwt=(JwtSecurityToken)validated;
            var issuedAt=new DateTimeOffset(jwt.ValidFrom,TimeSpan.Zero);
            var expiresAt=new DateTimeOffset(jwt.ValidTo,TimeSpan.Zero);
            if(expiresAt<=issuedAt || expiresAt-issuedAt>TimeSpan.FromSeconds(60)
                || issuedAt>clock.GetUtcNow().AddSeconds(1)
                || principal.FindFirstValue("proof_type")!="business-invitation-contact-v1"
                || principal.FindFirstValue("client")!="development-bff"
                || principal.FindFirstValue("purpose") is not ("CUSTOMER" or "STAFF")
                || principal.FindFirstValue("contact_method") is not ("VerifiedMobile" or "VerifiedEmail"))
                throw new ApiError(401,"INVITATION_PROOF_REJECTED");
            var commitmentText=principal.FindFirstValue("contact_commitment");
            if(!Guid.TryParse(principal.FindFirstValue("jti"),out var proofId) || proofId==Guid.Empty
                || !Guid.TryParse(principal.FindFirstValue("sub"),out var personId) || personId==Guid.Empty
                || !Guid.TryParse(principal.FindFirstValue("sid"),out var sessionId) || sessionId==Guid.Empty
                || !long.TryParse(principal.FindFirstValue("epoch"),NumberStyles.None,CultureInfo.InvariantCulture,out var epoch)
                || epoch<0
                || !Guid.TryParse(principal.FindFirstValue("invitation_id"),out var invitationId) || invitationId==Guid.Empty
                || !Guid.TryParse(principal.FindFirstValue("business_id"),out var businessId) || businessId==Guid.Empty
                || !TryDecodeCommitment(commitmentText, out var commitment))
                throw new ApiError(401,"INVITATION_PROOF_REJECTED");
            return new(proofId,personId,sessionId,epoch,"development-bff",invitationId,businessId,
                principal.FindFirstValue("purpose")!,InvitationAudience,principal.FindFirstValue("contact_method")!,
                commitment,issuedAt,expiresAt);
        }
        catch(Exception e) when(e is SecurityTokenException or ArgumentException or FormatException or InvalidCastException)
        {throw new ApiError(401,"INVITATION_PROOF_REJECTED");}
    }

    private static void ValidateInvitationBinding(InvitationProofBinding binding)
    {
        if(binding.InvitationId==Guid.Empty || binding.BusinessId==Guid.Empty
            || binding.Purpose is not ("CUSTOMER" or "STAFF") || binding.Audience!=InvitationAudience)
            throw new ApiError(401,"INVITATION_PROOF_REJECTED");
    }

    private static string Base64Url(byte[] value)
        =>Convert.ToBase64String(value).TrimEnd('=').Replace('+','-').Replace('/','_');

    private static bool TryDecodeCommitment(string? value,out byte[] commitment)
    {
        commitment=[];
        if(value is null || value.Length!=43 || !System.Text.RegularExpressions.Regex.IsMatch(value,@"\A[A-Za-z0-9_-]{43}\z"))
            return false;
        try
        {
            var decoded=Convert.FromBase64String(value.Replace('-','+').Replace('_','/')+"=");
            if(decoded.Length!=32 || Base64Url(decoded)!=value) return false;
            commitment=decoded;
            return true;
        }
        catch(FormatException) { return false; }
    }
}
