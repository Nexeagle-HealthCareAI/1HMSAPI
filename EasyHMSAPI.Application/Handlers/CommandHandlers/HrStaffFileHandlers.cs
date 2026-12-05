using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.ResponseModels.CommandResponseModels;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EasyHMSAPI.Application.Handlers.CommandHandlers
{
    /// <summary>Rules and storage names shared by the staff photo and staff document handlers.</summary>
    public static class HrStaffFiles
    {
        public const long MaxPhotoBytes = 5L * 1024 * 1024;
        public const long MaxDocumentBytes = 10L * 1024 * 1024;

        public static readonly string[] DocumentTypes =
            { "AADHAAR", "PAN_CARD", "APPOINTMENT_LETTER", "DEGREE", "REGISTRATION", "EXPERIENCE", "ID_PROOF", "OTHER" };

        private static readonly string[] PhotoExtensions = { ".jpg", ".jpeg", ".png", ".webp" };
        private static readonly string[] DocumentExtensions = { ".pdf", ".jpg", ".jpeg", ".png", ".webp" };

        public static string PhotoContainer(IConfiguration configuration) => configuration["BlobStorage:HrPhotosContainer"] ?? "hrphotos";
        public static string DocumentContainer(IConfiguration configuration) => configuration["BlobStorage:HrDocumentsContainer"] ?? "hrdocuments";

        /// <summary>Object-key prefix the storage service gives a single file stored under this id.</summary>
        public static string KeyPrefix(Guid id, string container) => $"{id}_{container}";

        public static string? CheckPhoto(IFormFile? file) => Check(file, PhotoExtensions, MaxPhotoBytes, "a JPEG, PNG or WebP picture", "5 MB");
        public static string? CheckDocument(IFormFile? file) => Check(file, DocumentExtensions, MaxDocumentBytes, "a PDF, JPEG, PNG or WebP file", "10 MB");

        private static string? Check(IFormFile? file, string[] extensions, long maxBytes, string kind, string maxLabel)
        {
            if (file == null || file.Length == 0) return "Choose a file to upload.";
            if (file.Length > maxBytes) return $"The file is larger than {maxLabel}.";
            var extension = Path.GetExtension(file.FileName ?? string.Empty).ToLowerInvariant();
            if (!extensions.Contains(extension)) return $"Upload {kind}.";
            return null;
        }
    }

    public static class HrStaffPhotos
    {
        /// <summary>
        /// A currently valid link for a stored staff photo. Signed links expire, so it is re-signed from the
        /// object key; a stored value that is only the key (not a link) is never handed to the browser.
        /// </summary>
        public static async Task<string?> FreshUrlAsync(IBlobStorageService? storage, string container, Guid hrEmployeeId, string stored, CancellationToken cancellationToken)
        {
            var fallback = stored.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? stored : null;
            if (storage == null) return fallback;
            var fresh = await storage.RefreshUrlAsync(container, HrStaffFiles.KeyPrefix(hrEmployeeId, container), fallback, cancellationToken);
            return fresh != null && fresh.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? fresh : null;
        }
    }

    public class UploadHrEmployeePhotoHandler : IRequestHandler<UploadHrEmployeePhotoRequestModel, HrStaffRecordResponseModel>
    {
        private readonly AppDbContext _context;
        private readonly IBlobStorageService _storage;
        private readonly string _container;

        public UploadHrEmployeePhotoHandler(AppDbContext context, IBlobStorageService storage, IConfiguration configuration)
        {
            _context = context;
            _storage = storage;
            _container = HrStaffFiles.PhotoContainer(configuration);
        }

        public async Task<HrStaffRecordResponseModel> Handle(UploadHrEmployeePhotoRequestModel request, CancellationToken cancellationToken)
        {
            var (employee, refusal) = await HrStaffRecordGuard.LoadAsync(_context, request, HrStaffRecordGuard.ManageEmployees, cancellationToken);
            if (refusal != null) return refusal;

            var problem = HrStaffFiles.CheckPhoto(request.File);
            if (problem != null) return HrStaffRecordGuard.Invalid(problem);

            string url;
            try
            {
                // One photo per person: storing under the staff member's id replaces the previous one.
                url = await _storage.UploadAsync(employee!.HrEmployeeId.ToString(), request.File, _container, cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                return HrStaffRecordGuard.Invalid(ex.Message);
            }
            if (string.IsNullOrEmpty(url)) return HrStaffRecordGuard.Invalid("The photo could not be saved. Try again.");

            // The column holds 500 characters; a longer signed link is replaced by the object key, since
            // every read re-signs the link from the key anyway.
            employee.PhotoObjectUrl = url.Length <= 500 ? url : HrStaffFiles.KeyPrefix(employee.HrEmployeeId, _container);
            employee.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
            return new HrStaffRecordResponseModel { Success = true, Message = "Photo saved.", Id = employee.HrEmployeeId, Url = url };
        }
    }

    public class RemoveHrEmployeePhotoHandler : IRequestHandler<RemoveHrEmployeePhotoRequestModel, HrStaffRecordResponseModel>
    {
        private readonly AppDbContext _context;
        private readonly IBlobStorageService _storage;
        private readonly string _container;

        public RemoveHrEmployeePhotoHandler(AppDbContext context, IBlobStorageService storage, IConfiguration configuration)
        {
            _context = context;
            _storage = storage;
            _container = HrStaffFiles.PhotoContainer(configuration);
        }

        public async Task<HrStaffRecordResponseModel> Handle(RemoveHrEmployeePhotoRequestModel request, CancellationToken cancellationToken)
        {
            var (employee, refusal) = await HrStaffRecordGuard.LoadAsync(_context, request, HrStaffRecordGuard.ManageEmployees, cancellationToken);
            if (refusal != null) return refusal;

            if (employee!.PhotoObjectUrl != null)
            {
                try { await _storage.DeleteAsync(employee.HrEmployeeId.ToString(), _container, cancellationToken); }
                catch (InvalidOperationException) { /* storage not configured: the link is cleared all the same */ }
                employee.PhotoObjectUrl = null;
                employee.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync(cancellationToken);
            }
            return new HrStaffRecordResponseModel { Success = true, Message = "Photo removed.", Id = employee.HrEmployeeId };
        }
    }

    public class AddHrEmployeeDocumentHandler : IRequestHandler<AddHrEmployeeDocumentRequestModel, HrStaffRecordResponseModel>
    {
        private readonly AppDbContext _context;
        private readonly IBlobStorageService _storage;
        private readonly string _container;

        public AddHrEmployeeDocumentHandler(AppDbContext context, IBlobStorageService storage, IConfiguration configuration)
        {
            _context = context;
            _storage = storage;
            _container = HrStaffFiles.DocumentContainer(configuration);
        }

        public async Task<HrStaffRecordResponseModel> Handle(AddHrEmployeeDocumentRequestModel request, CancellationToken cancellationToken)
        {
            var (employee, refusal) = await HrStaffRecordGuard.LoadAsync(_context, request, HrStaffRecordGuard.ManageEmployees, cancellationToken);
            if (refusal != null) return refusal;

            var type = (request.DocumentType ?? string.Empty).Trim().ToUpperInvariant();
            if (!HrStaffFiles.DocumentTypes.Contains(type))
                return HrStaffRecordGuard.Invalid("Choose what kind of document this is.");
            var problem = HrStaffFiles.CheckDocument(request.File);
            if (problem != null) return HrStaffRecordGuard.Invalid(problem);

            var document = new HrEmployeeDocument
            {
                HospitalId = employee!.HospitalId,
                HrEmployeeId = employee.HrEmployeeId,
                DocumentType = type,
                Title = HrStaffRecordGuard.Clean(request.Title),
                FileName = Path.GetFileName(request.File!.FileName ?? "document"),
                ContentType = request.File.ContentType,
                SizeBytes = request.File.Length,
                UploadedByUserId = request.CallerUserId,
                UploadedAt = DateTime.UtcNow
            };
            if (document.FileName.Length > 260) document.FileName = document.FileName[^260..];

            string url;
            try
            {
                // Each document is stored under its own id, so several can be kept per person.
                url = await _storage.UploadAsync(document.HrEmployeeDocumentId.ToString(), request.File, _container, cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                return HrStaffRecordGuard.Invalid(ex.Message);
            }
            if (string.IsNullOrEmpty(url)) return HrStaffRecordGuard.Invalid("The document could not be saved. Try again.");

            document.StorageUrl = url.Length > 2000 ? null : url;
            _context.HrEmployeeDocument.Add(document);
            await _context.SaveChangesAsync(cancellationToken);
            return new HrStaffRecordResponseModel { Success = true, Message = "Document saved.", Id = document.HrEmployeeDocumentId, Url = url };
        }
    }

    public class RemoveHrEmployeeDocumentHandler : IRequestHandler<RemoveHrEmployeeDocumentRequestModel, HrStaffRecordResponseModel>
    {
        private readonly AppDbContext _context;
        public RemoveHrEmployeeDocumentHandler(AppDbContext context) => _context = context;

        public async Task<HrStaffRecordResponseModel> Handle(RemoveHrEmployeeDocumentRequestModel request, CancellationToken cancellationToken)
        {
            var (employee, refusal) = await HrStaffRecordGuard.LoadAsync(_context, request, HrStaffRecordGuard.ManageEmployees, cancellationToken);
            if (refusal != null) return refusal;

            var document = await _context.HrEmployeeDocument.FirstOrDefaultAsync(d =>
                d.HrEmployeeDocumentId == request.DocumentId && d.HrEmployeeId == employee!.HrEmployeeId && !d.IsDeleted, cancellationToken);
            if (document == null)
                return new HrStaffRecordResponseModel { Success = false, NotFound = true, Message = "Document not found on this staff record." };

            document.IsDeleted = true;
            document.DeletedAt = DateTime.UtcNow;
            document.DeletedByUserId = request.CallerUserId;
            await _context.SaveChangesAsync(cancellationToken);
            return new HrStaffRecordResponseModel { Success = true, Message = "Document removed.", Id = document.HrEmployeeDocumentId };
        }
    }
}
