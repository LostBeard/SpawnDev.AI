using System.Text.Json;

/// <summary>A form as OpenAI's clients send it to /v1/images/edits, as the JSON that <c>AiApiRouter</c> reads.</summary>
internal static class ImageForm
{
    public static async Task<JsonElement> ToJsonAsync(HttpRequest request)
    {
        var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
        var body = new Dictionary<string, object?>();
        foreach (var (name, value) in form)
            body[name] = name is "n" or "seed" && int.TryParse(value, out var number) ? number : value.ToString();
        var pictures = new List<object>();
        foreach (var file in form.Files)
        {
            using var bytes = new MemoryStream();
            await file.CopyToAsync(bytes, request.HttpContext.RequestAborted);
            var picture = new { image_url = $"data:{file.ContentType};base64,{Convert.ToBase64String(bytes.GetBuffer(), 0, (int)bytes.Length)}" };
            if (file.Name == "mask") body["mask"] = picture; else pictures.Add(picture);
        }
        if (pictures.Count > 0) body["images"] = pictures;
        return JsonSerializer.SerializeToElement(body);
    }
}
