OPTION CASEMAP:NONE
EXTERN original_add:PROC
EXTERN original_data:DWORD

.code

fixture_prefixed_prologue PROC FRAME
    db 040h, 053h
    .pushreg rbx
    sub rsp, 20h
    .allocstack 20h
    .endprolog
    mov ebx, ecx
    call original_add
    add eax, ebx
    add rsp, 20h
    pop rbx
    ret
fixture_prefixed_prologue ENDP

fixture_relative_prologue PROC FRAME
    mov eax, original_data
    sub rsp, 28h
    .allocstack 28h
    .endprolog
    add eax, ecx
    add rsp, 28h
    ret
fixture_relative_prologue ENDP

fixture_branch_into_prologue PROC FRAME
    sub rsp, 28h
    .allocstack 28h
    .endprolog
    xor eax, eax
    jne fixture_branch_into_prologue
    add rsp, 28h
    ret
fixture_branch_into_prologue ENDP

END
