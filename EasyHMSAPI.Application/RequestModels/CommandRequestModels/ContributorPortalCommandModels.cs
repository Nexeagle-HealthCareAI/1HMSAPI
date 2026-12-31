using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.RequestModels.CommandRequestModels
{
    // Every contributor request carries the signed-in contributor, set from the session by the controller, never from the body.
    [ExcludeFromCodeCoverage]
    public abstract class ContributorRequest
    {
        public Guid ContributorId { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class RegisterContributorRequestModel : ContributorRequest, IRequest<RegisterContributorResponseModel>
    {
        public string? FullName { get; set; }
        public string? PhotoUrl { get; set; }
        public string? Bio { get; set; }
        // doctors
        public string? Speciality { get; set; }
        public string? Qualification { get; set; }
        public string? RegistrationNumber { get; set; }
        public string? RegistrationCouncil { get; set; }
        public string? RegistrationYear { get; set; }
        // health workers and writers
        public string? RoleTitle { get; set; }
        public string? Organisation { get; set; }
        public string? FieldOfWork { get; set; }
        public string? Profession { get; set; }
        public bool Consent { get; set; }
    }

    // The author sets, changes or clears (null) the date an article goes live. Only until readers have seen it.
    [ExcludeFromCodeCoverage]
    public class ScheduleContributorArticleRequestModel : ContributorRequest, IRequest<ContributorArticleResponseModel>
    {
        public string Slug { get; set; } = null!;
        public DateTime? ScheduledFor { get; set; }
    }

    // Working notes on an article, for the people working on it. LIST, ADD (Body, and the Quote it is about) or RESOLVE (CommentId).
    [ExcludeFromCodeCoverage]
    public class ArticleCommentsRequestModel : ContributorRequest, IRequest<CoAuthorResponseModel>
    {
        public const string List = "LIST";
        public const string Add = "ADD";
        public const string Resolve = "RESOLVE";
        public string Slug { get; set; } = null!;
        public string Action { get; set; } = List;
        public string? Quote { get; set; }
        public string? Body { get; set; }
        public Guid? CommentId { get; set; }
    }

    // Co-authors of an article: list them, invite one (the article's author only), or remove one (the author, or the person themself).
    [ExcludeFromCodeCoverage]
    public class ChangeCoAuthorsRequestModel : ContributorRequest, IRequest<CoAuthorResponseModel>
    {
        public const string List = "LIST";
        public const string Invite = "INVITE";
        public const string Remove = "REMOVE";
        public string Slug { get; set; } = null!;
        public string Action { get; set; } = List;
        public Guid? PersonId { get; set; }
    }

    // The signed-in person's waiting co-author invitations; with a Slug, their answer to one of them.
    [ExcludeFromCodeCoverage]
    public class AnswerCoAuthorInviteRequestModel : ContributorRequest, IRequest<CoAuthorResponseModel>
    {
        public string? Slug { get; set; }
        public bool Accept { get; set; }
    }

    // Verified contributors whose name contains the words typed.
    [ExcludeFromCodeCoverage]
    public class SearchContributorsRequestModel : ContributorRequest, IRequest<CoAuthorResponseModel>
    {
        public string? Query { get; set; }
    }

    // Adds (or changes) the email a signed-in contributor can also sign in with. The code is one sent to that email by otp/send.
    [ExcludeFromCodeCoverage]
    public class LinkContributorEmailRequestModel : ContributorRequest, IRequest<RegisterContributorResponseModel>
    {
        public string? Email { get; set; }
        public string? Code { get; set; }
    }

    // The public profile: photo, bio and links. A field left out (null) is not changed; an empty one is cleared.
    [ExcludeFromCodeCoverage]
    public class UpdateContributorProfileRequestModel : ContributorRequest, IRequest<RegisterContributorResponseModel>
    {
        public string? PhotoUrl { get; set; }
        public string? Bio { get; set; }
        public string? LinkedInUrl { get; set; }
        public string? OrcidId { get; set; }
        public string? ScholarUrl { get; set; }
        public string? WebsiteUrl { get; set; }
    }

    // Create (Slug null) or edit (Slug set) the contributor's own article.
    [ExcludeFromCodeCoverage]
    public class SaveContributorArticleRequestModel : ContributorRequest, IRequest<ContributorArticleResponseModel>
    {
        public string? Slug { get; set; }
        public string? Type { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Content { get; set; }
        public string? CoverImageUrl { get; set; }
        public string? CoverImageAlt { get; set; }
        public string? RelatedConditionSlug { get; set; }
        public string? Disclosure { get; set; }
        public string? References { get; set; }
        // What the article is about (topic slugs). Null leaves them as they are; an empty list clears them.
        public List<string>? Tags { get; set; }
        // The kind of sector update. Null leaves it as it is; an empty string clears it.
        public string? Kind { get; set; }
        // A new web address for an article that has never been live. Null leaves it as it is.
        public string? NewSlug { get; set; }
        // The updatedAt the writer last saw. When it no longer matches, someone else has saved since and this save is refused (409).
        public DateTime? IfUpdatedAt { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class SubmitContributorArticleRequestModel : ContributorRequest, IRequest<ContributorArticleResponseModel>
    {
        public string Slug { get; set; } = null!;
        // The author agreed that the reviewer may publish the article if it is right, and will tell them if it is not.
        public bool SubmitConsent { get; set; }
    }

    // The assigned doctor's decision. APPROVE needs AccuracyConfirmed; REQUEST_CHANGES needs a comment of 10 or more characters.
    [ExcludeFromCodeCoverage]
    public class ReviewContributorArticleRequestModel : ContributorRequest, IRequest<ContributorArticleResponseModel>
    {
        public const string Approve = "APPROVE";
        public const string RequestChanges = "REQUEST_CHANGES";

        public string Slug { get; set; } = null!;
        public string? Decision { get; set; }
        public string? Comment { get; set; }
        public bool AccuracyConfirmed { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class CreateContributorTopicRequestModel : ContributorRequest, IRequest<ContributorTopicResponseModel>
    {
        public string? Title { get; set; }
        public string? Type { get; set; }
        public string? Outline { get; set; }
        public string? WhyItMatters { get; set; }
        public string? ConditionSlug { get; set; }
        public string? References { get; set; }
        // Ignored: a doctor's topic is always written by the team and reviewed by that doctor; anyone else writes their own.
        public bool RequestWriter { get; set; }
    }

    // Answer a "needs detail" request: only the fields sent are changed, and the request goes back to SUBMITTED.
    [ExcludeFromCodeCoverage]
    public class AddContributorTopicDetailRequestModel : ContributorRequest, IRequest<ContributorTopicResponseModel>
    {
        public Guid TopicId { get; set; }
        public string? Outline { get; set; }
        public string? WhyItMatters { get; set; }
        public string? ConditionSlug { get; set; }
        public string? References { get; set; }
        public HashSet<string> Provided { get; set; } = new();
    }

    // CMS: ACCEPT (creates a draft for the contributor), DECLINE (reason) or ASK_DETAIL (message).
    [ExcludeFromCodeCoverage]
    public class DecideTopicRequestModel : IRequest<DecideTopicResponseModel>
    {
        public const string Accept = "ACCEPT";
        public const string Decline = "DECLINE";
        public const string AskDetail = "ASK_DETAIL";

        public Guid TopicId { get; set; }
        public string Action { get; set; } = null!;
        public string? Note { get; set; }
        public string? ActorName { get; set; }
        // For ACCEPT of a topic whose doctor asked for a writer: who writes it. A contributor, or the NexEagle content team (writes in the CMS).
        public Guid? WriterContributorId { get; set; }
        public bool ContentTeam { get; set; }
    }
}
