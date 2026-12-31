using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>Create / partially update a Health Wiki article from the CMS. The rules live in IHealthArticleService.</summary>
    public class SaveHealthArticleHandler : IRequestHandler<SaveHealthArticleRequestModel, SaveHealthArticleResponseModel>
    {
        private readonly IHealthArticleService _articles;
        private readonly AppDbContext _context;

        public SaveHealthArticleHandler(IHealthArticleService articles, AppDbContext context)
        {
            _articles = articles;
            _context = context;
        }

        public async Task<SaveHealthArticleResponseModel> Handle(SaveHealthArticleRequestModel request, CancellationToken cancellationToken)
        {
            // Topics and kind are checked before anything is saved, so a bad value changes nothing.
            var (tags, tagProblem) = HealthArticleRules.NormalizeTags(request.Tags);
            if (request.Tags != null && tagProblem != null) return Bad(tagProblem);
            var kind = HealthArticleRules.NormalizeKind(request.Kind);
            if (!string.IsNullOrWhiteSpace(request.Kind) && kind == null) return Bad("That kind of article is not known.");

            var response = await _articles.SaveAsync(request, cancellationToken);
            if (!response.Success || response.Slug == null || (request.Tags == null && request.Kind == null)) return response;

            // They belong to the article itself, not to its text, so they are not held back with an edit that is waiting for review.
            var row = await _context.HealthArticles.FirstOrDefaultAsync(a => a.Slug == response.Slug, cancellationToken);
            if (row == null) return response;
            if (request.Tags != null) row.Tags = tags;
            if (request.Kind != null) row.Kind = row.Type == HealthArticle.TypeSectorUpdate ? kind : null;
            await _context.SaveChangesAsync(cancellationToken);
            if (response.Article != null)
            {
                response.Article.Tags = HealthArticleRules.SplitTags(row.Tags);
                response.Article.Kind = row.Type == HealthArticle.TypeSectorUpdate ? row.Kind : null;
            }
            return response;
        }

        private static SaveHealthArticleResponseModel Bad(string message) => new() { Success = false, StatusCode = 400, Message = message };
    }
}
