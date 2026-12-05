using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ETCGatewayAPI.Controllers
{
    [AllowAnonymous] // JWT টোকেন ছাড়াই যেন ব্রাউজারে পেজটি দেখা যায়
    [ApiExplorerSettings(IgnoreApi = true)] // ভবিষ্যতে Swagger চালু করলেও এটি API লিস্টে দেখাবে না
    public class HomeController : Controller
    {
        [HttpGet("/")]
        public IActionResult Index()
        {
            return View();
        }
    }
}