.text
.globl exported_function
.type exported_function, @function
exported_function:
    .fill 4, 1, 0x90
.size exported_function, . - exported_function

    .space 4
.type local_function, @function
local_function:
    .fill 4, 1, 0x90
.size local_function, . - local_function

    .space 4
.type unsized_function, @function
unsized_function:
    .byte 0x90
    .space 3

.section .note.GNU-stack,"",@progbits
