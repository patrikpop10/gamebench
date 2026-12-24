#include <stdio.h>

int g_counter = 5;
const char *g_message = "GameBench native fixture";

__attribute__((noinline)) int add(int a, int b)
{
    return a + b;
}

__attribute__((noinline)) int mul(int a, int b)
{
    return a * b;
}

__attribute__((noinline)) int choose(int x)
{
    if (x > 10)
        return add(x, 3);
    return mul(x, 2);
}

__attribute__((noinline)) int loop_sum(int n)
{
    int sum = 0;
    for (int i = 0; i < n; i++)
        sum += i;
    return sum;
}

__attribute__((noinline)) int read_global(void)
{
    return g_counter;
}

int main(void)
{
    printf("%s\n", g_message);
    return choose(loop_sum(g_counter));
}
