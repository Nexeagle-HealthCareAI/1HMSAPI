using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.CommandResponseModels
{
    [ExcludeFromCodeCoverage]
    public class RegisterContributorResponseModel
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; } = 200;
        public string? Message { get; set; }
        public ContributorMeInfo? Profile { get; set; }

        public static RegisterContributorResponseModel Ok(ContributorMeInfo profile) => new() { Success = true, StatusCode = 200, Profile = profile };
        public static RegisterContributorResponseModel Fail(int status, string message) => new() { Success = false, StatusCode = status, Message = message };
    }

    // Create, edit, submit and review of a contributor's article all answer with the article as the person sees it.
    [ExcludeFromCodeCoverage]
    public class ContributorArticleResponseModel
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; } = 200;
        public string? Message { get; set; }
        public MyArticleInfo? Article { get; set; }

        public static ContributorArticleResponseModel Ok(MyArticleInfo article, int status = 200) => new() { Success = true, StatusCode = status, Article = article };
        public static ContributorArticleResponseModel Fail(int status, string message) => new() { Success = false, StatusCode = status, Message = message };
    }

    // Creating a topic and adding detail to one both answer with the contributor's own view of it.
    [ExcludeFromCodeCoverage]
    public class ContributorTopicResponseModel
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; } = 200;
        public string? Message { get; set; }
        public MyTopicInfo? Topic { get; set; }

        public static ContributorTopicResponseModel Ok(MyTopicInfo topic, int status = 200) => new() { Success = true, StatusCode = status, Topic = topic };
        public static ContributorTopicResponseModel Fail(int status, string message) => new() { Success = false, StatusCode = status, Message = message };
    }

    // The CMS decision on a topic request answers with the request as the CMS sees it.
    [ExcludeFromCodeCoverage]
    public class DecideTopicResponseModel
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; } = 200;
        public string? Message { get; set; }
        public TopicRequestAdminInfo? Topic { get; set; }

        public static DecideTopicResponseModel Ok(TopicRequestAdminInfo topic) => new() { Success = true, StatusCode = 200, Topic = topic };
        public static DecideTopicResponseModel Fail(int status, string message) => new() { Success = false, StatusCode = status, Message = message };
    }

    // A person as shown when choosing or listing co-authors: nothing that is not already public on their articles.
    [ExcludeFromCodeCoverage]
    public class CoAuthorPerson
    {
        public Guid ContributorId { get; set; }
        public string Name { get; set; } = null!;
        // "MD, Cardiology" for a doctor, "Engineer, Northfield" for anyone else. May be empty.
        public string? Line { get; set; }
        // INVITED | ACCEPTED | DECLINED. Null in search results.
        public string? Status { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class ArticleCommentInfo
    {
        public Guid CommentId { get; set; }
        public string? Quote { get; set; }
        public string Body { get; set; } = null!;
        public string ByName { get; set; } = null!;
        // AUTHOR | COAUTHOR | REVIEWER: what the person who wrote it is on this article.
        public string ByRole { get; set; } = null!;
        public bool Mine { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool Resolved { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class CoAuthorInvite
    {
        public string Slug { get; set; } = null!;
        public string Title { get; set; } = null!;
        public string Type { get; set; } = null!;
        public string? AuthorName { get; set; }
        public DateTime InvitedAt { get; set; }
    }

    [ExcludeFromCodeCoverage]
    public class CoAuthorResponseModel
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; } = 200;
        public string? Message { get; set; }
        // A list of CoAuthorPerson or of CoAuthorInvite, depending on the call.
        public object? Data { get; set; }

        public static CoAuthorResponseModel Ok(object data) => new() { Success = true, Data = data };
        public static CoAuthorResponseModel Fail(int status, string message) => new() { Success = false, StatusCode = status, Message = message };
    }
}
