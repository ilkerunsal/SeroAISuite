// --- USING DIRECTIVES (Centralized at the top) ---
using Agent.API.Controllers;
using Agent.Application.Dtos;
using Agent.Application.Features.Chat.Queries;
using Agent.Application.Interfaces;
using Agent.Domain.Entities;
using Agent.Infrastructure.Services;
using AutoMapper;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using MathNet.Numerics.LinearAlgebra;
using MediatR;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static System.Runtime.InteropServices.JavaScript.JSType;

// --- Program.cs Top-Level Statements ---
var builder = WebApplication.CreateBuilder(args);

// --- ADD SERVICES TO THE CONTAINER (Dependency Injection) ---
builder.Services.AddControllers();
builder.Services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(ProcessChatQuery).Assembly));
builder.Services.AddAutoMapper(typeof(MappingProfile));
builder.Services.AddScoped<IUserAssetService, MockUserAssetService>();
builder.Services.AddScoped<IAiLanguageModelService, GeminiService>();
builder.Services.AddHttpClient("GeminiClient");

// RAG Services
builder.Services.AddSingleton<InMemoryVectorStore>();
builder.Services.AddScoped<DocumentIngestionService>();

// CORS Policy
builder.Services.AddCors();

// JWT Authentication Setup
var jwtSettings = builder.Configuration.GetSection("JwtSettings");
var secretKey = jwtSettings["SecretKey"];
if (string.IsNullOrEmpty(secretKey) || secretKey.Length < 64)
{
    throw new ArgumentException("JWT SecretKey must be configured in appsettings.json and be at least 64 characters long for HS512 algorithm.");
}
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwtSettings["Issuer"],
        ValidAudience = jwtSettings["Audience"],
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey))
    };
});
builder.Services.AddAuthorization();

var app = builder.Build();

// --- CONFIGURE THE HTTP REQUEST PIPELINE (Middleware) ---
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
app.UseHttpsRedirection();
app.UseDefaultFiles(); // Enables serving index.html
app.UseStaticFiles();  // Enables serving files from wwwroot
app.UseRouting();
app.UseCors(policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

// --- RAG DATA INGESTION (Run once on startup) ---
using (var scope = app.Services.CreateScope())
{
    var ingestionService = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
    // The PDF file name is kept generic here
    string pdfPath = Path.Combine(AppContext.BaseDirectory, "SERO Whitepaper.pdf");
    if (File.Exists(pdfPath))
    {
        Console.WriteLine($"Ingesting document from: {pdfPath}");
        await ingestionService.ProcessPdfAsync(pdfPath);
    }
    else
    {
        Console.WriteLine($"ERROR: PDF file not found at {pdfPath}. RAG will not be available.");
    }
}

app.Run();

/*
================================================================================
TYPE DECLARATIONS (Must be at the end of the file for Minimal API structure)
================================================================================
*/

#region RAG System Components
namespace Agent.Domain.Entities
{
    public record DocumentChunk(string Content, Vector<float> Embedding);
}
namespace Agent.Infrastructure.Services
{
    public class InMemoryVectorStore
    {
        private readonly List<DocumentChunk> _chunks = new();
        public void Add(DocumentChunk chunk)
        {
            _chunks.Add(chunk);
            Console.WriteLine($"Added chunk to vector store. Total chunks: {_chunks.Count}");
        }
        public IEnumerable<DocumentChunk> Search(Vector<float> queryVector, int topK = 3)
        {
            if (!_chunks.Any()) return Enumerable.Empty<DocumentChunk>();
            return _chunks.Select(chunk => new
            {
                Chunk = chunk,
                Similarity = CosineSimilarity(queryVector, chunk.Embedding)
            })
                .OrderByDescending(x => x.Similarity)
                .Take(topK)
                .Select(x => x.Chunk);
        }
        private double CosineSimilarity(Vector<float> v1, Vector<float> v2)
        {
            if (v1.L2Norm() == 0 || v2.L2Norm() == 0) return 0;
            return (v1.DotProduct(v2)) / (v1.L2Norm() * v2.L2Norm());
        }
    }
    public class DocumentIngestionService
    {
        private readonly IAiLanguageModelService _aiService;
        private readonly InMemoryVectorStore _vectorStore;
        public DocumentIngestionService(IAiLanguageModelService aiService, InMemoryVectorStore vectorStore)
        {
            _aiService = aiService;
            _vectorStore = vectorStore;
        }
        public async Task ProcessPdfAsync(string filePath)
        {
            var text = ExtractTextFromPdf(filePath);
            var chunks = ChunkText(text, 500);
            foreach (var chunkContent in chunks)
            {
                if (string.IsNullOrWhiteSpace(chunkContent)) continue;
                var embeddingArray = await _aiService.GetEmbeddingAsync(chunkContent);
                var embeddingVector = Vector<float>.Build.Dense(embeddingArray);
                _vectorStore.Add(new DocumentChunk(chunkContent, embeddingVector));
                await Task.Delay(250); // To avoid hitting API rate limits
            }
        }
        private string ExtractTextFromPdf(string filePath)
        {
            using var pdfReader = new PdfReader(filePath);
            using var pdfDocument = new PdfDocument(pdfReader);
            var text = new StringBuilder();
            for (int i = 1; i <= pdfDocument.GetNumberOfPages(); i++)
            {
                text.Append(PdfTextExtractor.GetTextFromPage(pdfDocument.GetPage(i)));
            }
            return text.ToString();
        }
        private IEnumerable<string> ChunkText(string text, int chunkSize)
        {
            for (int i = 0; i < text.Length; i += chunkSize)
            {
                yield return text.Substring(i, Math.Min(chunkSize, text.Length - i));
            }
        }
    }
}
#endregion

#region Core Application Components
namespace Agent.Domain.Entities
{
    public class UserAsset
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public Dictionary<string, string> Attributes { get; set; } = new();
    }
}
namespace Agent.Application.Dtos
{
    public record UserAssetDto(string Id, string Name, string Type, Dictionary<string, string> Attributes);
    public class MappingProfile : Profile { public MappingProfile() { CreateMap<UserAsset, UserAssetDto>(); } }
}
namespace Agent.Application.Interfaces
{
    public interface IUserAssetService { Task<List<UserAsset>> GetUserAssetsAsync(string userId); }
    public interface IAiLanguageModelService
    {
        Task<JsonElement> GetResponseAsync(string finalPrompt);
        Task<float[]> GetEmbeddingAsync(string text);
    }
}
namespace Agent.Application.Features.Chat.Queries
{
    public class ProcessChatQuery : IRequest<JsonElement>
    {
        public string UserQuestion { get; set; } = string.Empty;
        public string Language { get; set; } = "English";
        public string Personality { get; set; } = "professional";
        public string UserId { get; set; } = string.Empty;
    }
    public class ProcessChatQueryHandler : IRequestHandler<ProcessChatQuery, JsonElement>
    {
        private readonly IUserAssetService _userAssetService;
        private readonly IAiLanguageModelService _aiService;
        private readonly IConfiguration _configuration;
        private readonly InMemoryVectorStore _vectorStore;
        public ProcessChatQueryHandler(IUserAssetService userAssetService, IAiLanguageModelService aiService, IConfiguration configuration, InMemoryVectorStore vectorStore)
        {
            _userAssetService = userAssetService;
            _aiService = aiService;
            _configuration = configuration;
            _vectorStore = vectorStore;
        }
        public async Task<JsonElement> Handle(ProcessChatQuery request, CancellationToken cancellationToken)
        {
            var queryEmbeddingArray = await _aiService.GetEmbeddingAsync(request.UserQuestion);
            var queryVector = Vector<float>.Build.Dense(queryEmbeddingArray);
            var relevantChunks = _vectorStore.Search(queryVector);
            var retrievedContext = string.Join("\n---\n", relevantChunks.Select(c => c.Content));
            var assets = await _userAssetService.GetUserAssetsAsync(request.UserId);
            var personalityPrompts = new Dictionary<string, string>
            {
                ["professional"] = "You are a helpful and professional assistant...",
                ["enthusiast"] = "You are an energetic and enthusiastic gaming buddy! 🚀...",
                ["sage"] = "You are a wise sage..."
            };
            personalityPrompts.TryGetValue(request.Personality, out var personalityPrompt);
            var platformName = _configuration.GetValue<string>("PlatformName") ?? "the platform";
            var finalPrompt = $@"
                {personalityPrompt}
                You must answer in {request.Language}.

                [CONTEXT FROM DOCUMENTS]
                Use the following context from the knowledge base to answer the user's question. This information is highly relevant and should be prioritized. If the context is empty or not relevant, state that you don't have information on that topic from the documents.
                Context: """"{retrievedContext}""""

                [USER CONTEXT DATA]
                User Assets: { JsonSerializer.Serialize(assets)}

            [USER QUESTION]
            { request.UserQuestion}
            ";
            return await _aiService.GetResponseAsync(finalPrompt);
        }
    }
}
namespace Agent.Infrastructure.Services
{
    public class MockUserAssetService : IUserAssetService
    {
        private readonly Dictionary<string, List<UserAsset>> _userAssets = new()
        {
            ["user-123"] = new List<UserAsset> { new() { Id = "asset-001", Name = "Sero Sword", Type = "NFT", Attributes = new() { { "Rarity", "Epic" } } } }
        };
        public Task<List<UserAsset>> GetUserAssetsAsync(string userId)
        {
            _userAssets.TryGetValue(userId, out var assets);
            return Task.FromResult(assets ?? new List<UserAsset>());
        }
    }
    public class GeminiService : IAiLanguageModelService
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;
        private readonly string _apiKey;
        private readonly string _chatModelUrl;
        private readonly string _embeddingModelUrl;
        public GeminiService(IHttpClientFactory httpClientFactory, IConfiguration configuration)
        {
            _httpClientFactory = httpClientFactory;
            _configuration = configuration;
            _apiKey = _configuration["LanguageModel:ApiKey"]!;
            _chatModelUrl = _configuration["LanguageModel:ApiUrl"]!;
            _embeddingModelUrl = "https://generativelanguage.googleapis.com/v1beta/models/text-embedding-004:embedContent";
        }
        public async Task<JsonElement> GetResponseAsync(string finalPrompt)
        {
            var client = _httpClientFactory.CreateClient("GeminiClient");
            var url = $"{_chatModelUrl}?key={_apiKey}";
            var apiRequestPayload = new { contents = new[] { new { parts = new[] { new { text = finalPrompt } } } } };
            var response = await client.PostAsJsonAsync(url, apiRequestPayload);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        public async Task<float[]> GetEmbeddingAsync(string text)
        {
            var client = _httpClientFactory.CreateClient("GeminiClient");
            var url = $"{_embeddingModelUrl}?key={_apiKey}";
            var payload = new { model = "models/text-embedding-004", content = new { parts = new[] { new { text } } } };
            var response = await client.PostAsJsonAsync(url, payload);
            response.EnsureSuccessStatusCode();
            var jsonResponse = await response.Content.ReadFromJsonAsync<JsonElement>();
            var values = jsonResponse.GetProperty("embedding").GetProperty("values").EnumerateArray().Select(v => v.GetSingle()).ToArray();
            return values;
        }
    }
}
namespace Agent.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ChatController : ControllerBase
    {
        private readonly IMediator _mediator;
        public ChatController(IMediator mediator) { _mediator = mediator; }

        [Authorize]
        [HttpPost("query")]
        public async Task<IActionResult> ProcessChatQuery([FromBody] ChatRequest request)
        {
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userId)) return Unauthorized();
            var query = new ProcessChatQuery { UserQuestion = request.UserQuestion, Language = request.Language, Personality = request.Personality, UserId = userId };
            var result = await _mediator.Send(query);
            return Ok(result);
        }

        [AllowAnonymous]
        [HttpPost("token")]
        public IActionResult GenerateToken([FromBody] LoginRequest loginRequest)
        {
            if (loginRequest.Username == "testuser" && loginRequest.Password == "password")
            {
                var jwtSettings = HttpContext.RequestServices.GetRequiredService<IConfiguration>().GetSection("JwtSettings");
                var issuer = jwtSettings["Issuer"];
                var audience = jwtSettings["Audience"];
                var key = Encoding.UTF8.GetBytes(jwtSettings["SecretKey"]!);
                var tokenDescriptor = new SecurityTokenDescriptor
                {
                    Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "user-123"), new Claim(ClaimTypes.Name, loginRequest.Username) }),
                    Expires = DateTime.UtcNow.AddHours(1),
                    Issuer = issuer,
                    Audience = audience,
                    SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha512Signature)
                };
                var tokenHandler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
                var token = tokenHandler.CreateToken(tokenDescriptor);
                var jwtToken = tokenHandler.WriteToken(token);
                return Ok(new { Token = jwtToken });
            }
            return Unauthorized();
        }
    }
    public record ChatRequest(string UserQuestion, string Language, string Personality);
    public record LoginRequest(string Username, string Password);
}
#endregion