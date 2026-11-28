int original_add(int value)
{
    return value + 2;
}

int hidden_add(int value)
{
    return value + 8;
}

int z_original_multiply(int value)
{
    return value * 2;
}

int original_data = 37;

__declspec(noinline) int fixture_nonleaf(int value)
{
    volatile int local = value + original_data;
    if (value > 20)
        local += 5;
    return original_add(local) + 3;
}
