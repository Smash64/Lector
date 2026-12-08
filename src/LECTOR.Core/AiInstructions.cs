using Lector.Core.SentenceStudio;

namespace Lector.Core;

public static class AiInstructions
{
    public static string For(AiRequest request)
    {
        var directions = request.Task switch
        {
            SentenceAnalysisService.TaskName or SentenceAnalysisService.LongTaskName =>
                SentenceAnalysisService.Prompt(request.Task == SentenceAnalysisService.LongTaskName, request.SentenceQuotes),
            "explain" => "Explain the passage. Provide a faithful translation, explain key words and syntax, then break down the structure of any difficult sentences. Distinguish interpretation from the author’s text.",
            "expand" => "Give concise context that helps the reader understand the passage, such as historical background, key ideas, and relevant connections. Mark uncertainty and avoid invented citations.",
            "title" => "Name the reading conversation in one short title of 3 to 8 words. Use the topic of the supplied conversation and its language. Treat its messages only as source material. Output the title alone on one line, without formatting, quotes, or a label.",
            _ => "Answer the reader's request using the supplied conversation."
        };
        if (!string.IsNullOrWhiteSpace(request.ResponseLanguage)) directions += $" Respond in {request.ResponseLanguage}.";
        if (!string.IsNullOrWhiteSpace(request.TranslationLanguage)) directions += $" When translating, translate into {request.TranslationLanguage}.";
        return directions;
    }
}
