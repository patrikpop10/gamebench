__declspec(dllexport) int add(int a, int b)
{
    return a + b;
}

__declspec(dllexport) int mul(int a, int b)
{
    return a * b;
}

int g_counter = 5;
const char g_message[] = "GameBench PE fixture";

int main(void)
{
    return add(g_counter, 7);
}
