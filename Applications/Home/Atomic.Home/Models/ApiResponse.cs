namespace Atomic.Home.Models;

public class ApiResponse<T>
{
    public bool? Success { get; set; }

    public T? Data { get; set; }
}
