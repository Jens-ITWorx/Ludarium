using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };

try
{
    using var response = await client.GetAsync("http://127.0.0.1:8734/health/ready");
    return response.IsSuccessStatusCode ? 0 : 1;
}
catch (HttpRequestException)
{
    return 1;
}
catch (TaskCanceledException)
{
    return 1;
}
