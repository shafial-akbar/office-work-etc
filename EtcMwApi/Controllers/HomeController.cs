using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EtcMwApi.Controllers
{
    [AllowAnonymous] // JWT বা অথেনটিকেশন ছাড়াই যেন ব্রাউজারে পেজটি দেখা যায়
    [ApiExplorerSettings(IgnoreApi = true)] // ভবিষ্যতে Swagger চালু করলেও এটি API লিস্টে দেখাবে না
    public class HomeController : Controller
    {
        [HttpGet("/")]
        public IActionResult Index([FromServices] IWebHostEnvironment env)
        {
            var filePath = Path.Combine(env.ContentRootPath, "Views", "Home", "Index.cshtml");
            if (!System.IO.File.Exists(filePath))
            {
                return NotFound($"Index file not found at: {filePath}");
            }

            var html = System.IO.File.ReadAllText(filePath);

            // ফাইলের শুরুতে @{ Layout = null; } জাতীয় Razor কোড থাকলে তা বাদ দিয়ে <!DOCTYPE থেকে নেওয়া হচ্ছে
            var docStart = html.IndexOf("<!DOCTYPE", StringComparison.OrdinalIgnoreCase);
            if (docStart > 0)
            {
                html = html.Substring(docStart);
            }

            return Content(html, "text/html; charset=utf-8");
        }
    }
}