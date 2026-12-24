namespace GameBench.DecompilerFixture;

public class Player
{
    public int Health;
    public int MaxHealth = 100;
    public string Name = "player";
    private static int s_value = 42;

    public int GetHealth() => Health;

    public string GetName() => Name;

    public void SetHealth(int value) => Health = value;

    public int Add(int a, int b) => a + b;

    public bool IsAlive() => Health > 0;

    public int Compute(int x) => x * 2 + 1;

    public string Describe() => Name + ": " + Health + "/" + MaxHealth;

    public int Factorial(int n)
    {
        int result = 1;
        for (int i = 1; i <= n; i++)
        {
            result *= i;
        }
        return result;
    }

    public string Pick(bool flag)
    {
        if (flag)
            return "yes";
        return "no";
    }

    public void Damage(int amount)
    {
        Health = System.Math.Max(0, Health - amount);
    }

    public static int ReadStatic() => s_value;

    public int PropertyValue { get; set; }

    public string Caller() => Pick(true);
}

public static class MathHelpers
{
    public static int Double(int value) => value + value;
}
