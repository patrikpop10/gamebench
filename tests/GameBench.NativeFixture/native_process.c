#include <stdio.h>
#include <string.h>
#include <unistd.h>

int g_counter = 5;

__attribute__((noinline)) int add(int a, int b)
{
    return a + b;
}

__attribute__((noinline)) int read_global(void)
{
    return g_counter;
}

int main(void)
{
    setvbuf(stdout, NULL, _IONBF, 0);
    printf("READY %d\n", (int)getpid());
    char line[128];
    while (fgets(line, sizeof(line), stdin) != NULL)
    {
        int a, b, value;
        if (sscanf(line, "CALL_ADD %d %d", &a, &b) == 2)
            printf("RESULT %d\n", add(a, b));
        else if (strstr(line, "CALL_READ_GLOBAL") != NULL)
            printf("RESULT %d\n", read_global());
        else if (sscanf(line, "WRITE_GLOBAL %d", &value) == 1)
        {
            g_counter = value;
            printf("OK\n");
        }
        else if (strstr(line, "PING") != NULL)
            printf("PONG\n");
        else
            printf("ERR\n");
    }
    return 0;
}
