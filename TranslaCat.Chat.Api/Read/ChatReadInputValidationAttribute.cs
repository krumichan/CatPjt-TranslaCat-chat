using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace TranslaCat.Chat.Api.Read;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ChatReadInputValidationAttribute : ActionFilterAttribute
{
    /// <summary>
    /// MVC의 기본 콘텐츠 타입 필터에 앞서 기존 읽음 요청의 바인딩 오류 응답을 구성하도록 순서를 지정한다.
    /// </summary>
    public ChatReadInputValidationAttribute()
    {
        // MVC의 UnsupportedContentTypeFilter보다 먼저 binding 오류를 같은 BE envelope로 처리한다.
        Order = -3100;
    }

    /// <summary>
    /// 읽음 요청의 모델 오류를 기존 HTTP 응답 봉투로 변환하고 액션 실행을 중단한다.
    /// </summary>
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (context.ModelState.IsValid)
        {
            return;
        }

        // 액션을 실행하기 전에 결과를 지정해 잘못된 요청이 읽음 트랜잭션을 시작하지 않게 한다.
        var responses = context.HttpContext.RequestServices.GetRequiredService<ChatReadHttpResponses>();
        context.Result = new ObjectResult(responses.Error(
            context.HttpContext,
            500,
            "",
            "Message <읽음 요청 형식 또는 입력 값이 올바르지 않습니다.>"))
        {
            StatusCode = 500
        };
    }
}
