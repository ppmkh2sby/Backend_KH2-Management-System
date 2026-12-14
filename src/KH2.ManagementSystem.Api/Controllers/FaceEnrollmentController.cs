using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using KH2.ManagementSystem.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace KH2.ManagementSystem.Api.Controllers;

[ApiController]
[Authorize(Roles = "Santri")]
[Route("api/v1/face-enrollment")]
public sealed class FaceEnrollmentController(
    AppDbContext dbContext,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    ILogger<FaceEnrollmentController> logger) : ControllerBase
{
    private static readonly string[] Poses =
        ["lurus", "sedikit-kiri", "sedikit-kanan", "menengadah", "menunduk"];
    private static readonly HashSet<string> ImageTypes =
        ["image/jpeg", "image/png", "image/webp"];
    private const long MaxImageBytes = 5 * 1024 * 1024;
    private static readonly Action<ILogger, int, string, Exception?> LogServiceFailure =
        LoggerMessage.Define<int, string>(LogLevel.Warning, new EventId(1, "FaceServiceFailure"),
            "Face service returned {StatusCode} for {Path}");
    private static readonly Action<ILogger, Exception?> LogServiceUnavailable =
        LoggerMessage.Define(LogLevel.Warning, new EventId(2, "FaceServiceUnavailable"),
            "Face service is unavailable");

    [HttpPost("validate-capture")]
    [RequestSizeLimit(MaxImageBytes + 1024 * 1024)]
    public async Task<IActionResult> ValidateCapture(
        IFormFile? image,
        [FromForm] string? expectedPose,
        CancellationToken cancellationToken)
    {
        if (await GetSantriUserIdAsync(cancellationToken) is null)
            return NotFound(new { detail = "Akun santri tidak ditemukan." });

        if (image is null || !IsValidImage(image) || !Poses.Contains(expectedPose))
            return BadRequest(new { detail = "Foto atau pose tidak valid." });

        using var content = new MultipartFormDataContent();
        content.Add(CreateImageContent(image), "image", "capture.jpg");
        content.Add(new StringContent(expectedPose!), "expectedPose");
        return await ForwardAsync("v1/enrollment/validate-capture", content, cancellationToken);
    }

    [HttpPost]
    [RequestSizeLimit(26 * 1024 * 1024)]
    public async Task<IActionResult> Enroll(
        List<IFormFile>? images,
        CancellationToken cancellationToken)
    {
        var userId = await GetSantriUserIdAsync(cancellationToken);
        if (userId is null)
            return NotFound(new { detail = "Akun santri tidak ditemukan." });

        if (images is null || images.Count != 5 || images.Any(image => !IsValidImage(image)))
            return BadRequest(new { detail = "Pendaftaran memerlukan tepat lima foto JPEG, PNG, atau WebP, masing-masing maksimal 5 MB." });

        // Validate the submitted bytes again; earlier browser checks are not authoritative.
        for (var index = 0; index < Poses.Length; index++)
        {
            using var validationContent = new MultipartFormDataContent();
            validationContent.Add(CreateImageContent(images[index]), "image", "capture.jpg");
            validationContent.Add(new StringContent(Poses[index]), "expectedPose");
            var validation = await ForwardAsync("v1/enrollment/validate-capture", validationContent, cancellationToken);
            if (validation is not OkObjectResult { Value: JsonElement result })
                return validation;

            if (result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty("isValid", out var isValid) ||
                isValid.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
                return StatusCode(502, new { detail = "Respons validasi layanan wajah tidak valid." });

            if (!isValid.GetBoolean())
            {
                var reason = result.TryGetProperty("reason", out var detail) && detail.ValueKind == JsonValueKind.String
                    ? detail.GetString()
                    : "Pose wajah belum sesuai.";
                return Ok(new { isAccepted = false, providerProfileId = (string?)null,
                    reason = $"Foto ke-{index + 1} ({Poses[index]}): {reason}" });
            }
        }

        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(userId.Value.ToString()), "userId");
        foreach (var image in images)
            content.Add(CreateImageContent(image), "images", "capture.jpg");

        return await ForwardAsync("v1/enrollment", content, cancellationToken);
    }

    private async Task<Guid?> GetSantriUserIdAsync(CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return null;

        return await dbContext.Santris.AsNoTracking()
            .Where(santri => santri.UserId == userId)
            .Select(santri => (Guid?)santri.UserId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static bool IsValidImage(IFormFile image) =>
        image.Length is > 0 and <= MaxImageBytes && ImageTypes.Contains(image.ContentType);

    private static StreamContent CreateImageContent(IFormFile image)
    {
        var content = new StreamContent(image.OpenReadStream());
        content.Headers.ContentType = new MediaTypeHeaderValue(image.ContentType);
        return content;
    }

    private async Task<IActionResult> ForwardAsync(
        string path,
        MultipartFormDataContent content,
        CancellationToken cancellationToken)
    {
        var baseUrl = configuration["FaceRecognition:BaseUrl"];
        var apiKey = configuration["FaceRecognition:ApiKey"];
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var origin) ||
            origin.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(apiKey) || apiKey.Length < 32)
            return StatusCode(503, new { detail = "Layanan pendaftaran wajah belum dikonfigurasi." });

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin.ToString().TrimEnd('/') + "/" + path));
        request.Headers.Add("X-Face-Service-Key", apiKey);
        request.Content = content;

        try
        {
            var client = httpClientFactory.CreateClient("FaceRecognition");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LogServiceFailure(logger, (int)response.StatusCode, path, null);
                return StatusCode(502, new { detail = "Layanan wajah gagal memproses foto." });
            }

            var result = await JsonSerializer.DeserializeAsync<JsonElement>(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
            return Ok(result);
        }
        catch (HttpRequestException error)
        {
            LogServiceUnavailable(logger, error);
            return StatusCode(503, new { detail = "Layanan wajah tidak dapat dijangkau." });
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(504, new { detail = "Layanan wajah tidak merespons tepat waktu." });
        }
        catch (JsonException error)
        {
            LogServiceUnavailable(logger, error);
            return StatusCode(502, new { detail = "Respons layanan wajah tidak valid." });
        }
    }
}
