using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TeachingAssistant.Application.Contracts;
using TeachingAssistant.WebAPI.Authentication;

namespace TeachingAssistant.WebAPI.Controllers;

[ApiController]
[Route("auth")]
public class AuthController : ControllerBase
{
    private readonly IAuthenticationSchemeProvider _schemes;

    public AuthController(IAuthenticationSchemeProvider schemes)
    {
        _schemes = schemes;
    }

    /// <summary>
    /// Sends the browser to Google's sign-in page; after sign-in it returns to the given page of the app.
    /// </summary>
    /// <response code="302">Redirect to Google's sign-in page</response>
    /// <response code="400">Google sign-in is not configured (client ID or secret missing)</response>
    [HttpGet("login")]
    [AllowAnonymous]
    public async Task<IActionResult> LoginAsync([FromQuery] string? returnUrl)
    {
        if (await _schemes.GetSchemeAsync(TeacherAuthentication.GoogleScheme) is null)
        {
            return Problem(title: "Google sign-in is not configured.", statusCode: StatusCodes.Status400BadRequest);
        }

        var target = !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) ? returnUrl : "/";
        return Challenge(new AuthenticationProperties { RedirectUri = target }, TeacherAuthentication.GoogleScheme);
    }

    /// <summary>
    /// Returns the signed-in teacher.
    /// </summary>
    /// <response code="200">The signed-in teacher's email, name and picture</response>
    /// <response code="401">Not signed in</response>
    [HttpGet("me")]
    public ActionResult<CurrentUserResponse> GetCurrentUser()
    {
        return Ok(new CurrentUserResponse
        {
            Email = User.FindFirstValue(ClaimTypes.Email) ?? string.Empty,
            Name = User.FindFirstValue(ClaimTypes.Name),
            PictureUrl = User.FindFirstValue(TeacherAuthentication.PictureClaim),
        });
    }

    /// <summary>
    /// Signs the teacher out by deleting the session cookie.
    /// </summary>
    /// <response code="204">Signed out (or was not signed in)</response>
    [HttpPost("logout")]
    [AllowAnonymous]
    public async Task<IActionResult> LogoutAsync()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return NoContent();
    }
}
